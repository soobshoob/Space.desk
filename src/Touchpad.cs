using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using static SpaceDesk.Native;

namespace SpaceDesk;

/// <summary>
/// Жест тачпада «двумя пальцами вверх по рабочему столу». Прокрутка тачпада до перехвата мыши не доходит,
/// поэтому касания читаются напрямую с тачпада (Raw Input, цифровой планшет: страница 0x0D, устройство 0x05).
/// </summary>
internal static class Touchpad
{
    [StructLayout(LayoutKind.Sequential)]
    private struct RAWINPUTDEVICE { public ushort UsagePage, Usage; public uint Flags; public IntPtr Target; }

    [DllImport("user32.dll", SetLastError = true)] private static extern bool RegisterRawInputDevices([In] RAWINPUTDEVICE[] devices, uint count, uint size);
    [DllImport("user32.dll")] private static extern uint GetRawInputData(IntPtr raw, uint command, IntPtr data, ref uint size, uint headerSize);
    [DllImport("user32.dll", EntryPoint = "GetRawInputDeviceInfoW")] private static extern uint GetRawInputDeviceInfo(IntPtr device, uint command, IntPtr data, ref uint size);
    [DllImport("hid.dll")] private static extern int HidP_GetCaps(IntPtr preparsed, IntPtr caps);
    [DllImport("hid.dll")] private static extern int HidP_GetValueCaps(int reportType, IntPtr valueCaps, ref ushort length, IntPtr preparsed);
    [DllImport("hid.dll")] private static extern int HidP_GetUsageValue(int reportType, ushort usagePage, ushort link, ushort usage, out uint value, IntPtr preparsed, IntPtr report, uint reportLength);
    [DllImport("hid.dll")] private static extern int HidP_GetUsages(int reportType, ushort usagePage, ushort link, [Out] ushort[] usages, ref uint length, IntPtr preparsed, IntPtr report, uint reportLength);
    [DllImport("user32.dll")] private static extern IntPtr WindowFromPoint(POINT point);
    [DllImport("user32.dll")] private static extern IntPtr GetAncestor(IntPtr hwnd, uint flags);

    private const int HidpOk = 0x00110000;

    private sealed class Device
    {
        public IntPtr Preparsed;
        public readonly List<ushort> Links = new();   // группы данных отдельных пальцев
        public double RangeY = 1;
        public bool Usable;
    }

    private static readonly Dictionary<IntPtr, Device> Devices = new();
    private static IntPtr _buffer;
    private static uint _bufferSize;
    private static bool _active, _fired, _logged;
    private static double _startX, _startY;
    private static long _lastTwo;

    /// <summary>Двумя пальцами вверх по рабочему столу. Вызывается в потоке интерфейса.</summary>
    public static event Action? DesktopSwipeUp;

    public static void Register(IntPtr hwnd)
    {
        var devices = new[] { new RAWINPUTDEVICE { UsagePage = 0x0D, Usage = 0x05, Flags = 0x00000100 /* RIDEV_INPUTSINK */, Target = hwnd } };
        bool ok = RegisterRawInputDevices(devices, 1, (uint)Marshal.SizeOf<RAWINPUTDEVICE>());
        Log.Write("Тачпад: чтение касаний " + (ok ? "включено" : "не включилось, код " + Marshal.GetLastWin32Error()));
    }

    private static Device Describe(IntPtr handle)
    {
        var device = new Device();
        try
        {
            uint size = 0;
            GetRawInputDeviceInfo(handle, 0x20000005 /* RIDI_PREPARSEDDATA */, IntPtr.Zero, ref size);
            if (size == 0) return device;
            device.Preparsed = Marshal.AllocHGlobal((int)size);
            GetRawInputDeviceInfo(handle, 0x20000005, device.Preparsed, ref size);

            IntPtr caps = Marshal.AllocHGlobal(64);
            int status = HidP_GetCaps(device.Preparsed, caps);
            ushort count = (ushort)Marshal.ReadInt16(caps, 48); // NumberInputValueCaps
            Marshal.FreeHGlobal(caps);
            if (status != HidpOk || count == 0) return device;

            IntPtr values = Marshal.AllocHGlobal(72 * count);
            if (HidP_GetValueCaps(0 /* ввод */, values, ref count, device.Preparsed) == HidpOk)
            {
                for (int i = 0; i < count; i++)
                {
                    IntPtr item = values + 72 * i;
                    ushort page = (ushort)Marshal.ReadInt16(item, 0);
                    ushort link = (ushort)Marshal.ReadInt16(item, 6);
                    bool range = Marshal.ReadByte(item, 12) != 0;
                    ushort usageMin = (ushort)Marshal.ReadInt16(item, 56), usageMax = (ushort)Marshal.ReadInt16(item, 58);
                    bool isY = page == 0x01 && (range ? usageMin <= 0x31 && 0x31 <= usageMax : usageMin == 0x31);
                    if (!isY) continue;
                    int max = Marshal.ReadInt32(item, 44), min = Marshal.ReadInt32(item, 40);
                    if (max > min) device.RangeY = max - min;
                    if (!device.Links.Contains(link)) device.Links.Add(link);
                }
            }
            Marshal.FreeHGlobal(values);
            device.Usable = device.Links.Count >= 2;
            Log.Write($"Тачпад: устройство описано, пальцев в отчёте {device.Links.Count}, высота {device.RangeY:0}");
        }
        catch (Exception ex) { Log.Write("Тачпад: устройство не описано — " + ex.Message); }
        return device;
    }

    /// <summary>Сообщение WM_INPUT.</summary>
    public static void OnInput(IntPtr lParam)
    {
        try
        {
            uint header = (uint)(8 + IntPtr.Size * 2);
            uint size = 0;
            GetRawInputData(lParam, 0x10000003 /* RID_INPUT */, IntPtr.Zero, ref size, header);
            if (size == 0 || size > 65536) return;
            if (size > _bufferSize)
            {
                if (_buffer != IntPtr.Zero) Marshal.FreeHGlobal(_buffer);
                _buffer = Marshal.AllocHGlobal((int)size);
                _bufferSize = size;
            }
            uint read = size;
            if (GetRawInputData(lParam, 0x10000003, _buffer, ref read, header) == uint.MaxValue) return;
            if (Marshal.ReadInt32(_buffer, 0) != 2 /* RIM_TYPEHID */) return;
            IntPtr handle = Marshal.ReadIntPtr(_buffer, 8);
            if (!Devices.TryGetValue(handle, out Device? device)) Devices[handle] = device = Describe(handle);
            if (!device.Usable) return;

            int reportSize = Marshal.ReadInt32(_buffer, (int)header), reports = Marshal.ReadInt32(_buffer, (int)header + 4);
            var usages = new ushort[8];
            for (int r = 0; r < reports; r++)
            {
                IntPtr report = _buffer + (int)header + 8 + r * reportSize;
                int down = 0;
                double sumX = 0, sumY = 0;
                foreach (ushort link in device.Links)
                {
                    uint length = (uint)usages.Length;
                    if (HidP_GetUsages(0, 0x0D, link, usages, ref length, device.Preparsed, report, (uint)reportSize) != HidpOk) continue;
                    bool tip = false;
                    for (int i = 0; i < length; i++) if (usages[i] == 0x42) tip = true; // палец касается
                    if (!tip) continue;
                    if (HidP_GetUsageValue(0, 0x01, link, 0x31, out uint y, device.Preparsed, report, (uint)reportSize) != HidpOk) continue;
                    down++;
                    sumY += y;
                    if (HidP_GetUsageValue(0, 0x01, link, 0x30, out uint x, device.Preparsed, report, (uint)reportSize) == HidpOk) sumX += x;
                }
                // Сколько пальцев всего в этом кадре (если тачпад сообщает): три пальца — системный жест, его не трогаем.
                int total = down;
                if (HidP_GetUsageValue(0, 0x0D, 0, 0x54, out uint contacts, device.Preparsed, report, (uint)reportSize) == HidpOk && contacts > 0) total = (int)contacts;
                Step(down, total, down > 0 ? sumX / down : 0, down > 0 ? sumY / down : 0, device.RangeY);
            }
        }
        catch (Exception ex)
        {
            if (!_logged) { _logged = true; Log.Write("Тачпад: ошибка разбора — " + ex.Message); }
        }
    }

    /// <summary>Спрашиваем первым: курсор над панелью, которая сама листается вверх и вниз? Аргументы — место курсора и направление (1 — вверх).</summary>
    public static Func<POINT, int, bool>? OverPanel;

    /// <summary>Курсор над карточкой уведомления? Аргументы — место и направление движения пальцев.</summary>
    public static Func<POINT, int, int, bool>? OverToast;

    private static void Step(int down, int total, double x, double y, double range)
    {
        long now = Environment.TickCount64;
        if (down == 2 && total == 2)
        {
            if (!_active || now - _lastTwo > 250) { _active = true; _fired = false; _startX = x; _startY = y; }
            _lastTwo = now;
            // Смахивание карточки уведомления в любую сторону.
            double dx = x - _startX;
            double dy = _startY - y;
            if (!_fired && Math.Max(Math.Abs(dx), Math.Abs(dy)) > range * 0.10 && OverToast != null)
            {
                GetCursorPos(out POINT over);
                bool sideways = Math.Abs(dx) >= Math.Abs(dy);
                if (OverToast(over, sideways ? Math.Sign(dx) : 0, sideways ? 0 : -Math.Sign(dy))) { _fired = true; return; }
            }
            // Почти вертикальное движение над плеером: листает источники.
            if (!_fired && Math.Abs(dy) > range * 0.12 && Math.Abs(dy) > 1.5 * Math.Abs(x - _startX) && OverPanel != null)
            {
                GetCursorPos(out POINT at);
                if (OverPanel(at, dy > 0 ? 1 : -1)) { _fired = true; return; }
            }
            // Вверх по тачпаду — координата уменьшается. Порог: шестая часть высоты тачпада.
            if (!_fired && _startY - y > range * 0.16)
            {
                _fired = true;
                GetCursorPos(out POINT cursor);
                IntPtr root = GetAncestor(WindowFromPoint(cursor), 2 /* GA_ROOT */);
                var name = new System.Text.StringBuilder(64);
                GetClassName(root, name, name.Capacity);
                string cls = name.ToString();
                bool desktop = cls == "Progman" || cls == "WorkerW";
                if (desktop) { Log.Write("Тачпад: два пальца вверх по рабочему столу"); DesktopSwipeUp?.Invoke(); }
            }
        }
        else if (down != 2 || total != 2)
        {
            if (total > 2 || down == 0) _active = false;
        }
    }
}
