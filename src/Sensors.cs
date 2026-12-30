using System;
using System.Collections.Generic;
using System.IO.MemoryMappedFiles;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Microsoft.Win32;

namespace SpaceDesk;

/// <summary>Снимок показателей. Нет данных — отрицательное число или пустой список.</summary>
internal sealed class Readings
{
    public double Cpu, CpuGhz = -1, CpuTemp = -1;
    public double RamUsed, RamTotal, Commit, CommitLimit, Cache;
    public int Processes, Threads;
    public string GpuName = "", OtherGpuName = "";
    public double Gpu = -1, GpuTemp = -1, GpuFan = -1, GpuMemory = -1, GpuMemoryTotal = -1, OtherGpu = -1;
    public double SystemTemp = -1;
    public List<(string name, double rpm)> Fans = new();
}

/// <summary>
/// Показатели компьютера без драйвера и прав администратора. Нагрузка процессора и памяти снимается раз в секунду всегда (для графика),
/// остальное — только пока открыта вкладка «Система».
/// Температуру и вентилятор видеокарты сообщает её драйвер (как в Диспетчере задач), общий датчик — ACPI.
/// Температура процессора и вентиляторы ноутбука Windows программам не отдаёт: их берём у HWiNFO, если он запущен и делится данными.
/// </summary>
internal static class Sensors
{
    public const int Points = 60;
    public static volatile Readings Now = new();
    private static readonly double[] CpuLine = Blank(), RamLine = Blank(), GpuLine = Blank();
    private static double[] Blank() => Enumerable.Repeat(-1.0, Points).ToArray(); // −1 — измерения ещё не было
    private static Timer? _timer;
    private static int _busy;
    private static long _wanted;
    private static ulong _idle, _total;
    private static int _ticks, _reported;

    public static string CpuName { get; private set; } = "";
    public static int Cores { get; private set; }
    public static int RamSpeed { get; private set; }
    private static double _baseMhz;
    private static string _model = "";

    public static void Start()
    {
        _timer ??= new Timer(_ => Sample(), null, 0, 1000);
        _ = Task.Run(Describe);
    }

    /// <summary>Вкладка на экране: ближайшие секунды снимать всё.</summary>
    public static void Want()
    {
        long before = Interlocked.Exchange(ref _wanted, Environment.TickCount64);
        if (Environment.TickCount64 - before > 3000) _timer?.Change(300, 1000); // вкладку только что открыли: не ждать целую секунду
    }

    public static double[] History(string what)
    {
        double[] line = what == "cpu" ? CpuLine : what == "ram" ? RamLine : GpuLine;
        lock (line) return (double[])line.Clone();
    }

    private static void Push(double[] line, double value)
    {
        lock (line)
        {
            Array.Copy(line, 1, line, 0, Points - 1);
            line[Points - 1] = Math.Clamp(value, 0, 100);
        }
    }

    private static void Describe()
    {
        try
        {
            using RegistryKey? key = Registry.LocalMachine.OpenSubKey(@"HARDWARE\DESCRIPTION\System\CentralProcessor\0");
            CpuName = Shorten(key?.GetValue("ProcessorNameString") as string ?? "");
            _baseMhz = key?.GetValue("~MHz") is int mhz ? mhz : 0;
        }
        catch { }
        try
        {
            using (var cpu = new System.Management.ManagementObjectSearcher("SELECT NumberOfCores FROM Win32_Processor"))
                foreach (System.Management.ManagementBaseObject item in cpu.Get()) Cores += Convert.ToInt32(item["NumberOfCores"]);
            using (var ram = new System.Management.ManagementObjectSearcher("SELECT ConfiguredClockSpeed FROM Win32_PhysicalMemory"))
                foreach (System.Management.ManagementBaseObject item in ram.Get()) RamSpeed = Math.Max(RamSpeed, Convert.ToInt32(item["ConfiguredClockSpeed"] ?? 0));
            using (var pc = new System.Management.ManagementObjectSearcher("SELECT Manufacturer, Model FROM Win32_ComputerSystem"))
                foreach (System.Management.ManagementBaseObject item in pc.Get()) _model = item["Manufacturer"] + " " + item["Model"];
        }
        catch (Exception ex) { Log.Write("Показатели, описание: " + ex.Message); }
    }

    private static string Shorten(string name)
    {
        foreach (string word in new[] { "(R)", "(TM)", "(tm)", "CPU", "Processor", "Laptop GPU", "Graphics", "with Radeon" }) name = name.Replace(word, " ");
        int at = name.IndexOf('@');
        if (at > 0) name = name.Substring(0, at);
        return string.Join(' ', name.Split(' ', StringSplitOptions.RemoveEmptyEntries));
    }

    private static void Sample()
    {
        if (Interlocked.Exchange(ref _busy, 1) == 1) return;
        try
        {
            var r = new Readings();
            if (Native.GetSystemTimes(out Native.FILETIME idle, out Native.FILETIME kernel, out Native.FILETIME user))
            {
                ulong total = kernel.Value + user.Value; // время ядра уже включает простой
                ulong di = idle.Value - _idle, dt = total - _total;
                if (_total != 0 && dt > 0) r.Cpu = Math.Clamp(100.0 * (dt - Math.Min(di, dt)) / dt, 0, 100);
                _idle = idle.Value; _total = total;
            }
            (r.RamUsed, r.RamTotal) = SystemInfo.Memory();
            Push(CpuLine, r.Cpu);
            Push(RamLine, r.RamTotal > 0 ? 100 * r.RamUsed / r.RamTotal : 0);

            if (Environment.TickCount64 - Interlocked.Read(ref _wanted) < 3000)
            {
                _ticks++;
                Memory(r);
                Counters.Collect(r, _baseMhz);
                Hwinfo.Read(r);
                Asus.Read(r);
                if (r.Gpu >= 0) Push(GpuLine, r.Gpu);
                if (_ticks == 4 && Interlocked.Exchange(ref _reported, 1) == 0) Report(r);
            }
            else if (_ticks > 0) { _ticks = 0; Counters.Close(); }
            Now = r;
        }
        catch (Exception ex) { if (Interlocked.Exchange(ref _reported, 2) != 2) Log.Write("Показатели: " + ex.Message); }
        finally { Interlocked.Exchange(ref _busy, 0); }
    }

    /// <summary>Один раз за запуск: что на этом компьютере удалось прочитать.</summary>
    private static void Report(Readings r) =>
        Log.Write($"Показатели: {_model}; {CpuName}, ядер {Cores}, {r.CpuGhz:0.0} ГГц; ОЗУ {RamSpeed} МГц; видео «{r.GpuName}» {r.Gpu:0} % {r.GpuTemp:0.#}° вентилятор {r.GpuFan:0}; второе «{r.OtherGpuName}»; " +
                  $"процессор {r.CpuTemp:0.#}°; датчики ACPI: {Counters.Zones}; HWiNFO {(Hwinfo.Found ? "есть" : "нет")}, ASUS {Asus.State}, вентиляторов {r.Fans.Count}");

    [StructLayout(LayoutKind.Sequential)]
    private struct PERFORMANCE_INFORMATION
    {
        public uint cb;
        public UIntPtr CommitTotal, CommitLimit, CommitPeak, PhysicalTotal, PhysicalAvailable, SystemCache, KernelTotal, KernelPaged, KernelNonpaged, PageSize;
        public uint HandleCount, ProcessCount, ThreadCount;
    }
    [DllImport("kernel32.dll", EntryPoint = "K32GetPerformanceInfo")] private static extern bool GetPerformanceInfo(out PERFORMANCE_INFORMATION info, uint size);

    private static void Memory(Readings r)
    {
        if (!GetPerformanceInfo(out PERFORMANCE_INFORMATION p, (uint)Marshal.SizeOf<PERFORMANCE_INFORMATION>())) return;
        double page = (double)p.PageSize / (1024.0 * 1024 * 1024);
        r.Commit = (double)p.CommitTotal * page;
        r.CommitLimit = (double)p.CommitLimit * page;
        r.Cache = (double)p.SystemCache * page;
        r.Processes = (int)p.ProcessCount;
        r.Threads = (int)p.ThreadCount;
    }

    /// <summary>Счётчики производительности Windows и сведения драйвера видеокарты.</summary>
    private static class Counters
    {
        [DllImport("pdh.dll", CharSet = CharSet.Unicode)] private static extern uint PdhOpenQueryW(string? source, IntPtr user, out IntPtr query);
        [DllImport("pdh.dll", CharSet = CharSet.Unicode)] private static extern uint PdhAddEnglishCounterW(IntPtr query, string path, IntPtr user, out IntPtr counter);
        [DllImport("pdh.dll")] private static extern uint PdhCollectQueryData(IntPtr query);
        [DllImport("pdh.dll")] private static extern uint PdhCloseQuery(IntPtr query);
        [DllImport("pdh.dll")] private static extern uint PdhGetFormattedCounterArrayW(IntPtr counter, uint format, ref uint size, out uint count, IntPtr items);

        [DllImport("gdi32.dll")] private static extern int D3DKMTOpenAdapterFromLuid(ref OpenLuid data);
        [DllImport("gdi32.dll")] private static extern int D3DKMTCloseAdapter(ref uint handle);
        [DllImport("gdi32.dll")] private static extern int D3DKMTQueryAdapterInfo(ref QueryInfo data);
        [StructLayout(LayoutKind.Sequential)] private struct OpenLuid { public uint Low; public int High; public uint Handle; }
        [StructLayout(LayoutKind.Sequential)] private struct QueryInfo { public uint Handle; public int Type; public IntPtr Data; public uint Size; }

        private sealed class Adapter
        {
            public string Key = "", Name = "";
            public uint Low; public int High;
            public double Dedicated; // своя память, ГБ
            public double Load, Used;
        }

        private static IntPtr _query, _performance, _engines, _memory, _zones;
        private static readonly Dictionary<string, Adapter?> Adapters = new(StringComparer.OrdinalIgnoreCase);
        public static string Zones = "";

        private static void Open()
        {
            if (PdhOpenQueryW(null, IntPtr.Zero, out _query) != 0) { _query = IntPtr.Zero; return; }
            IntPtr Add(string path) => PdhAddEnglishCounterW(_query, path, IntPtr.Zero, out IntPtr counter) == 0 ? counter : IntPtr.Zero;
            _performance = Add(@"\Processor Information(_Total)\% Processor Performance");
            _engines = Add(@"\GPU Engine(*)\Utilization Percentage");
            _memory = Add(@"\GPU Adapter Memory(*)\Dedicated Usage");
            _zones = Add(@"\Thermal Zone Information(*)\High Precision Temperature");
        }

        public static void Close()
        {
            if (_query == IntPtr.Zero) return;
            PdhCloseQuery(_query);
            _query = IntPtr.Zero;
        }

        private static List<(string name, double value)> Values(IntPtr counter)
        {
            var list = new List<(string, double)>();
            if (counter == IntPtr.Zero) return list;
            const uint Format = 0x200 /* double */ | 0x8000 /* без ограничения сотней */;
            uint size = 0;
            PdhGetFormattedCounterArrayW(counter, Format, ref size, out _, IntPtr.Zero);
            if (size == 0) return list;
            IntPtr buffer = Marshal.AllocHGlobal((int)size);
            try
            {
                if (PdhGetFormattedCounterArrayW(counter, Format, ref size, out uint count, buffer) != 0) return list;
                for (int i = 0; i < count; i++)
                {
                    IntPtr item = buffer + i * 24; // имя (8), состояние (4 + 4), число (8)
                    if (Marshal.ReadInt32(item, 8) is not (0 or 1)) continue; // данных пока нет
                    list.Add((Marshal.PtrToStringUni(Marshal.ReadIntPtr(item)) ?? "", BitConverter.Int64BitsToDouble(Marshal.ReadInt64(item, 16))));
                }
            }
            finally { Marshal.FreeHGlobal(buffer); }
            return list;
        }

        public static void Collect(Readings r, double baseMhz)
        {
            if (_query == IntPtr.Zero) Open();
            if (_query == IntPtr.Zero || PdhCollectQueryData(_query) != 0) return;

            double performance = Values(_performance).Select(v => v.value).FirstOrDefault();
            if (performance > 0 && baseMhz > 0) r.CpuGhz = baseMhz * performance / 100 / 1000;

            var zones = Values(_zones).Select(z => (z.name, c: z.value / 10 - 273.15)).ToList();
            Zones = zones.Count == 0 ? "нет" : string.Join(", ", zones.Select(z => $"{z.name} {z.c:0.#}°"));
            // 27,85° — заглушка, которую возвращают многие платы без настоящего датчика.
            foreach (var (_, c) in zones) if (c is > 5 and < 115 && Math.Abs(c - 27.85) > 0.02) r.SystemTemp = Math.Max(r.SystemTemp, c);

            Video(r);
        }

        /// <summary>Из имени «…luid_0x00000000_0x0000D1B2_phys_0…» — какая это видеокарта.</summary>
        private static Adapter? Find(string name)
        {
            int at = name.IndexOf("luid_", StringComparison.OrdinalIgnoreCase);
            if (at < 0 || name.Length < at + 26) return null;
            string key = name.Substring(at, 26);
            if (Adapters.TryGetValue(key, out Adapter? known)) return known;
            Adapter? found = null;
            try
            {
                var adapter = new Adapter { Key = key, High = (int)Convert.ToUInt32(key.Substring(7, 8), 16), Low = Convert.ToUInt32(key.Substring(18, 8), 16) };
                var names = new byte[4 * 260 * 2];
                var sizes = new byte[24];
                if (Ask(adapter, 8 /* ADAPTERREGISTRYINFO */, names))
                {
                    string title = Encoding.Unicode.GetString(names, 0, 520);
                    adapter.Name = Shorten(title.Substring(0, Math.Max(0, title.IndexOf('\0'))));
                    if (Ask(adapter, 3 /* GETSEGMENTSIZE */, sizes)) adapter.Dedicated = BitConverter.ToUInt64(sizes, 0) / (1024.0 * 1024 * 1024);
                    if (adapter.Name.Length > 0 && !adapter.Name.Contains("Basic Render", StringComparison.OrdinalIgnoreCase)) found = adapter;
                }
            }
            catch { }
            Adapters[key] = found;
            return found;
        }

        private static bool Ask(Adapter adapter, int type, byte[] data)
        {
            var open = new OpenLuid { Low = adapter.Low, High = adapter.High };
            if (D3DKMTOpenAdapterFromLuid(ref open) != 0) return false;
            GCHandle pin = GCHandle.Alloc(data, GCHandleType.Pinned);
            try
            {
                var query = new QueryInfo { Handle = open.Handle, Type = type, Data = pin.AddrOfPinnedObject(), Size = (uint)data.Length };
                return D3DKMTQueryAdapterInfo(ref query) == 0;
            }
            finally { pin.Free(); D3DKMTCloseAdapter(ref open.Handle); }
        }

        private static void Video(Readings r)
        {
            // Как в Диспетчере задач: нагрузка карты — самый занятый её блок (3D, видео, копирование) по всем программам вместе.
            var blocks = new Dictionary<string, (Adapter card, double sum)>();
            foreach (var (name, value) in Values(_engines))
            {
                Adapter? card = Find(name);
                int at = name.IndexOf("_eng_", StringComparison.OrdinalIgnoreCase);
                if (card == null || at < 0) continue;
                string block = card.Key + name.Substring(at);
                blocks[block] = (card, (blocks.TryGetValue(block, out var old) ? old.sum : 0) + value);
            }
            var memory = new Dictionary<Adapter, double>();
            foreach (var (name, value) in Values(_memory)) if (Find(name) is { } card) memory[card] = value / (1024.0 * 1024 * 1024);

            List<Adapter> cards = Adapters.Values.OfType<Adapter>().ToList();
            foreach (Adapter card in cards)
            {
                card.Load = Math.Clamp(blocks.Values.Where(b => b.card == card).Select(b => b.sum).DefaultIfEmpty(0).Max(), 0, 100);
                card.Used = memory.TryGetValue(card, out double used) ? used : -1;
            }
            // Главная — та, у которой больше своей памяти; вторая (встроенная) — строкой рядом.
            cards = cards.OrderByDescending(c => c.Dedicated).ThenByDescending(c => c.Load).ToList();
            if (cards.Count == 0) return;
            Adapter main = cards[0];
            r.GpuName = main.Name;
            r.Gpu = main.Load;
            if (main.Dedicated >= 0.9) { r.GpuMemory = main.Used; r.GpuMemoryTotal = main.Dedicated; }
            Adapter? other = cards.Skip(1).FirstOrDefault(c => c.Name != main.Name);
            if (other != null) { r.OtherGpuName = other.Name; r.OtherGpu = other.Load; }

            foreach (Adapter card in cards)
            {
                var data = new byte[64]; // D3DKMT_ADAPTER_PERFDATA
                if (!Ask(card, 62 /* ADAPTERPERFDATA */, data)) continue;
                double fan = BitConverter.ToUInt32(data, 48), temp = BitConverter.ToUInt32(data, 56) / 10.0;
                if (card == main)
                {
                    if (temp is > 0 and < 130) r.GpuTemp = temp;
                    if (fan is > 0 and < 20000) r.GpuFan = fan;
                }
            }
        }
    }

    /// <summary>
    /// Ноутбуки ASUS: драйвер ATKACPI, который ставит сама ASUS, отвечает на запросы без прав администратора.
    /// Здесь только чтение (метод DSTS) — ничего не переключаем.
    /// </summary>
    private static class Asus
    {
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern Microsoft.Win32.SafeHandles.SafeFileHandle CreateFileW(string name, uint access, uint share, IntPtr security, uint mode, uint flags, IntPtr template);
        [DllImport("kernel32.dll", SetLastError = true)] private static extern bool DeviceIoControl(Microsoft.Win32.SafeHandles.SafeFileHandle device, uint code, byte[] input, int inputSize, byte[] output, int outputSize, out int returned, IntPtr overlapped);

        private static Microsoft.Win32.SafeHandles.SafeFileHandle? _device;
        private static bool _failed;
        public static string State = "нет";

        public static void Read(Readings r)
        {
            if (_failed) return;
            if (_device == null)
            {
                _device = CreateFileW(@"\\.\ATKACPI", 0xC0000000, 3, IntPtr.Zero, 3, 0x80, IntPtr.Zero);
                if (_device.IsInvalid) { _failed = true; return; }
            }
            int cpu = Ask(0x00120094), one = Ask(0x00110013), two = Ask(0x00110014), three = Ask(0x00110031);
            State = $"есть ({cpu:X}, {one:X}, {two:X}, {three:X})";
            if (r.CpuTemp < 0 && Value(cpu) is > 0 and < 130 and int t) r.CpuTemp = t;
            if (r.Fans.Count > 0) return; // HWiNFO уже дал обороты точнее
            void Fan(string name, int raw) { if (Value(raw) is >= 0 and <= 100 and int v && raw != 0) r.Fans.Add((name, v * 100)); }
            Fan(L.T("вентилятор ЦП"), one);
            Fan(L.T("вентилятор видео"), two);
            Fan(L.T("средний вентилятор"), three);
        }

        /// <summary>Старшая часть ответа — признак, что устройство есть; младшая — само значение.</summary>
        private static int Value(int raw) => (raw & 0xFFFF0000) == 0x00010000 ? raw & 0xFFFF : -1;

        private static int Ask(uint device)
        {
            var input = new byte[16];
            BitConverter.GetBytes(0x53545344u /* DSTS */).CopyTo(input, 0);
            BitConverter.GetBytes(8).CopyTo(input, 4);
            BitConverter.GetBytes(device).CopyTo(input, 8);
            var output = new byte[16];
            return DeviceIoControl(_device!, 0x0022240C, input, input.Length, output, output.Length, out _, IntPtr.Zero) ? BitConverter.ToInt32(output, 0) : 0;
        }
    }

    /// <summary>Общая память HWiNFO: её читают многие программы. Нужен запущенный HWiNFO с включённой «Shared Memory Support».</summary>
    private static class Hwinfo
    {
        private static DateTime _retry = DateTime.MinValue;
        public static bool Found { get; private set; }

        public static void Read(Readings r)
        {
            if (!Found && DateTime.Now < _retry) return;
            try
            {
                using MemoryMappedFile file = MemoryMappedFile.OpenExisting(@"Global\HWiNFO_SENS_SM2", MemoryMappedFileRights.Read);
                using MemoryMappedViewAccessor view = file.CreateViewAccessor(0, 0, MemoryMappedFileAccess.Read);
                uint magic = view.ReadUInt32(0), offset = view.ReadUInt32(32), size = view.ReadUInt32(36), count = view.ReadUInt32(40);
                if (magic != 0x53695748 || size < 292 || count > 20000 || offset + (long)size * count > view.Capacity) throw new InvalidOperationException();
                Found = true;
                int best = 0;
                var text = new byte[128];
                for (uint i = 0; i < count; i++)
                {
                    long at = offset + (long)size * i;
                    uint type = view.ReadUInt32(at);
                    if (type is not (1 or 3)) continue; // температура, вентилятор
                    view.ReadArray(at + 12, text, 0, 128);
                    int end = Array.IndexOf(text, (byte)0);
                    string label = Encoding.Latin1.GetString(text, 0, end < 0 ? 128 : end);
                    double value = view.ReadDouble(at + 284);
                    if (type == 3)
                    {
                        if (value is > 0 and < 20000 && !label.Contains("GPU", StringComparison.OrdinalIgnoreCase) && r.Fans.Count < 3) r.Fans.Add((label, value));
                        else if (value is > 0 and < 20000 && r.GpuFan < 0) r.GpuFan = value;
                        continue;
                    }
                    // Чем точнее название, тем лучше: пакет процессора, затем просто «CPU».
                    int rank = label is "CPU Package" or "CPU (Tctl/Tdie)" or "CPU Die (average)" ? 3 : label == "CPU" ? 2 : label.StartsWith("Core Max", StringComparison.Ordinal) ? 1 : 0;
                    if (rank > best && value is > 0 and < 130) { best = rank; r.CpuTemp = value; }
                }
            }
            catch { Found = false; _retry = DateTime.Now.AddSeconds(10); }
        }
    }
}

/// <summary>Вкладка «Система»: процессор, память, видеокарта с графиком за минуту, температуры и вентиляторы.</summary>
internal sealed class SystemPage
{
    private const double TileHeight = 118, GraphHeight = 34;
    public readonly Grid Root = new() { ColumnSpacing = 8, RowSpacing = 8, VerticalAlignment = VerticalAlignment.Center };
    private readonly Border[] _tiles = new Border[4];
    private readonly string[] _tips = { "", "", "", "" };
    private readonly bool _dark;

    public SystemPage(bool dark)
    {
        _dark = dark;
        Ui.Dark = dark;
        for (int i = 0; i < 2; i++)
        {
            Root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            Root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(TileHeight) });
        }
        for (int i = 0; i < 4; i++)
        {
            _tiles[i] = new Border { Background = Ui.Press, CornerRadius = new CornerRadius(12), Padding = new Thickness(11, 8, 11, 7) };
            Grid.SetRow(_tiles[i], i / 2);
            Grid.SetColumn(_tiles[i], i % 2);
            Root.Children.Add(_tiles[i]);
        }
    }

    /// <summary>Свежие числа. Сами плитки остаются на месте, иначе подсказка не успевала бы появиться.</summary>
    public void Update()
    {
        Sensors.Want();
        Readings r = Sensors.Now;
        bool dark = _dark;
        string gb = L.T(" ГБ");

        string cores = Sensors.Cores > 0 ? Sensors.Cores + L.T(" ядер") + " / " + Environment.ProcessorCount + L.T(" потоков") : "";
        Set(0, Graph(L.T("ЦП"), $"{r.Cpu:0} %", Sensors.History("cpu"), dark,
            Join(r.CpuGhz > 0 ? $"{r.CpuGhz:0.0}{L.T(" ГГц")}" : "", cores),
            r.Processes > 0 ? L.T("процессов ") + r.Processes : Sensors.CpuName), Sensors.CpuName);

        double ram = r.RamTotal > 0 ? 100 * r.RamUsed / r.RamTotal : 0;
        Set(1, Graph(L.T("ОЗУ"), $"{r.RamUsed:0.0}{L.T(" из ")}{r.RamTotal:0}{gb}", Sensors.History("ram"), dark,
            Join($"{L.T("свободно ")}{Math.Max(0, r.RamTotal - r.RamUsed):0.0}{gb}", Sensors.RamSpeed > 0 ? Sensors.RamSpeed + L.T(" МГц") : ""),
            r.CommitLimit > 0 ? $"{L.T("с файлом подкачки ")}{r.Commit:0}{L.T(" из ")}{r.CommitLimit:0}{gb}" : ""),
            r.Cache > 0 ? $"{ram:0} %, {L.T("кэш ")}{r.Cache:0.0}{gb}" : $"{ram:0} %");

        Set(2, Graph(L.T("Видео"), r.Gpu >= 0 ? $"{r.Gpu:0} %" : "—", Sensors.History("gpu"), dark,
            r.GpuName.Length > 0 ? r.GpuName : L.T("нет данных"),
            r.GpuMemoryTotal > 0 && r.GpuMemory >= 0 ? $"{L.T("память ")}{r.GpuMemory:0.0}{L.T(" из ")}{r.GpuMemoryTotal:0}{gb}"
                : r.OtherGpu >= 0 ? $"{r.OtherGpuName}: {r.OtherGpu:0} %" : ""),
            r.OtherGpu >= 0 ? $"{r.OtherGpuName}: {r.OtherGpu:0} %" : r.GpuName);

        Set(3, Heat(r, dark), L.T("Температуру процессора и вентиляторы ноутбука Windows программам не сообщает. Они появятся, если запущен HWiNFO и в нём включено «Shared Memory Support»."));
    }

    private static string Join(params string[] parts) => string.Join("  ·  ", parts.Where(p => p.Length > 0));

    private void Set(int index, UIElement content, string tip)
    {
        _tiles[index].Child = content;
        if (tip.Length == 0 || _tips[index].Length > 0) return; // подсказку ставим один раз
        _tips[index] = tip;
        ToolTipService.SetToolTip(_tiles[index], tip);
    }

    internal static Grid Line(string left, string right, double size = 12, bool strong = false, Brush? color = null)
    {
        var line = new Grid { ColumnSpacing = 8 };
        line.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        line.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        TextBlock name = Ui.Text(left, size, strong, strong ? 1 : 0.7);
        name.TextTrimming = TextTrimming.CharacterEllipsis;
        line.Children.Add(name);
        TextBlock value = Ui.Text(right, size, true);
        if (color != null) value.Foreground = color;
        Grid.SetColumn(value, 1);
        line.Children.Add(value);
        return line;
    }

    internal static TextBlock Small(string text)
    {
        TextBlock block = Ui.Text(text, 11, false, 0.65);
        block.TextTrimming = TextTrimming.CharacterEllipsis;
        return block;
    }

    private static StackPanel Graph(string name, string value, double[] history, bool dark, string first, string second)
    {
        var box = new StackPanel { Spacing = 2 };
        box.Children.Add(Line(name, value, 13, true));
        box.Children.Add(Chart(history, dark, name));
        box.Children.Add(Small(first));
        box.Children.Add(Small(second));
        return box;
    }

    /// <summary>График за последнюю минуту: линия и лёгкая заливка под ней. Шкала всегда от 0 до 100 %.</summary>
    internal static Grid Chart(double[] history, bool dark, string accent = "")
    {
        const double width = 100;
        Brush color = history[^1] >= 90 ? Ui.Warn(dark) : accent.Length > 0 && Ui.Accent(accent) is { } tint ? tint : Ui.Ink(dark);
        var line = new PointCollection();
        var fill = new PointCollection();
        for (int i = 0; i < history.Length; i++)
        {
            if (history[i] < 0) continue; // программа запущена меньше минуты назад
            var point = new Windows.Foundation.Point(width * i / (history.Length - 1), 1 + (GraphHeight - 2) * (1 - history[i] / 100));
            if (fill.Count == 0) fill.Add(new(point.X, GraphHeight));
            line.Add(point);
            fill.Add(point);
        }
        if (fill.Count > 0) fill.Add(new(width, GraphHeight));
        var canvas = new Grid { Height = GraphHeight, Margin = new Thickness(0, 2, 0, 3) };
        canvas.Children.Add(new Border { BorderBrush = Ui.Line, BorderThickness = new Thickness(0, 0, 0, 1) });
        canvas.Children.Add(new Polygon { Points = fill, Fill = color, Opacity = 0.14, Stretch = Stretch.None, RenderTransform = Wide() });
        canvas.Children.Add(new Polyline { Points = line, Stroke = color, StrokeThickness = 1.4, StrokeLineJoin = PenLineJoin.Round, Stretch = Stretch.None, RenderTransform = Wide() });
        return canvas;

        static ScaleTransform Wide() => new() { ScaleX = 1.85 }; // ширина плитки без полей — 185
    }

    private static StackPanel Heat(Readings r, bool dark)
    {
        var box = new StackPanel { Spacing = 1 };
        TextBlock head = Ui.Text(L.T("Температура"), 13, true);
        head.Margin = new Thickness(0, 0, 0, 1);
        box.Children.Add(head);
        int rows = 0;
        void Temp(string name, double value)
        {
            if (value < 0 || rows >= 5) return;
            rows++;
            box.Children.Add(Line(name, $"{value:0}°", 12, false, value >= 90 ? Ui.Warn(dark) : null));
        }
        void Fan(string name, double value)
        {
            if (value < 0 || rows >= 5) return;
            rows++;
            box.Children.Add(Line(name, $"{value:0}{L.T(" об/мин")}"));
        }
        Temp(L.T("процессор"), r.CpuTemp);
        Temp(L.T("видеокарта"), r.GpuTemp);
        if (r.CpuTemp < 0) Temp(L.T("общий датчик"), r.SystemTemp);
        Fan(L.T("вентилятор видео"), r.GpuFan);
        foreach (var (name, rpm) in r.Fans) Fan(name, rpm);
        if (rows == 0) box.Children.Add(Small(L.T("нет данных")));
        if (r.Fans.Count == 0 && r.GpuFan < 0 && rows < 5) box.Children.Add(Small(L.T("вентиляторы: нет данных")));
        return box;
    }
}
