using System;
using System.Linq;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

namespace SpaceDesk;

/// <summary>
/// Когда гасить экран, когда засыпать и что делать при закрытии крышки: те же значения, что в параметрах Windows,
/// отдельно для сети и для батареи. Меняется действующая схема питания.
/// </summary>
internal static class PowerPlan
{
    [DllImport("powrprof.dll")] private static extern uint PowerGetActiveScheme(IntPtr root, out IntPtr scheme);
    [DllImport("powrprof.dll")] private static extern uint PowerSetActiveScheme(IntPtr root, ref Guid scheme);
    [DllImport("powrprof.dll")] private static extern uint PowerReadACValueIndex(IntPtr root, ref Guid scheme, ref Guid group, ref Guid setting, out uint value);
    [DllImport("powrprof.dll")] private static extern uint PowerReadDCValueIndex(IntPtr root, ref Guid scheme, ref Guid group, ref Guid setting, out uint value);
    [DllImport("powrprof.dll")] private static extern uint PowerWriteACValueIndex(IntPtr root, ref Guid scheme, ref Guid group, ref Guid setting, uint value);
    [DllImport("powrprof.dll")] private static extern uint PowerWriteDCValueIndex(IntPtr root, ref Guid scheme, ref Guid group, ref Guid setting, uint value);
    [DllImport("powrprof.dll")] private static extern uint CallNtPowerInformation(int level, IntPtr input, int inputSize, out uint output, int outputSize);
    [DllImport("kernel32.dll")] private static extern IntPtr LocalFree(IntPtr memory);

    public enum What { Screen, Sleep, Lid }

    private static (Guid group, Guid setting) Id(What what) => what switch
    {
        What.Screen => (new("7516b95f-f776-4464-8c53-06167f40cc99"), new("3c0bc021-c8a8-4e07-a973-6b14cbcb2b7e")),
        What.Sleep => (new("238c9fa8-0aad-41ed-83f4-97be242c8f20"), new("29f6c1db-86da-48c5-9fdb-f2b67b1f44da")),
        _ => (new("4f971e89-eebd-4455-a8de-9e59040e7347"), new("5ca83367-6e45-459f-a27b-476b1d01c936")),
    };

    private static bool Scheme(out Guid scheme)
    {
        scheme = Guid.Empty;
        if (PowerGetActiveScheme(IntPtr.Zero, out IntPtr memory) != 0 || memory == IntPtr.Zero) return false;
        scheme = Marshal.PtrToStructure<Guid>(memory);
        LocalFree(memory);
        return true;
    }

    /// <summary>Экран и сон — минуты (0 — никогда), крышка — 0 ничего, 1 сон, 2 гибернация, 3 выключение. -1 — узнать не удалось.</summary>
    public static int Get(What what, bool mains)
    {
        if (!Scheme(out Guid scheme)) return -1;
        var (group, setting) = Id(what);
        uint value;
        uint code = mains ? PowerReadACValueIndex(IntPtr.Zero, ref scheme, ref group, ref setting, out value) : PowerReadDCValueIndex(IntPtr.Zero, ref scheme, ref group, ref setting, out value);
        if (code != 0) return -1;
        return what == What.Lid ? (int)value : value == 0 ? 0 : Math.Max(1, (int)Math.Round(value / 60.0));
    }

    public static bool Set(What what, bool mains, int value)
    {
        if (!Scheme(out Guid scheme)) return false;
        var (group, setting) = Id(what);
        uint raw = (uint)(what == What.Lid ? Math.Clamp(value, 0, 3) : Math.Clamp(value, 0, 24 * 60) * 60);
        uint code = mains ? PowerWriteACValueIndex(IntPtr.Zero, ref scheme, ref group, ref setting, raw) : PowerWriteDCValueIndex(IntPtr.Zero, ref scheme, ref group, ref setting, raw);
        if (code == 0) code = PowerSetActiveScheme(IntPtr.Zero, ref scheme); // без этого новое значение не вступает в силу
        Log.Write($"Питание: {what}, {(mains ? "сеть" : "батарея")} = {value}, код {code}");
        return code == 0;
    }

    public static bool HasBattery => Native.GetSystemPowerStatus(out Native.SYSTEM_POWER_STATUS p) && p.BatteryLifePercent <= 100 && (p.BatteryFlag & 128) == 0;
    public static bool OnMains => !Native.GetSystemPowerStatus(out Native.SYSTEM_POWER_STATUS p) || p.ACLineStatus != 0;

    /// <summary>Какая-то программа просит не гасить экран: так делают плееры и браузеры, пока идёт видео.</summary>
    public static bool ScreenHeld => CallNtPowerInformation(16 /* SystemExecutionState */, IntPtr.Zero, 0, out uint state, 4) == 0 && (state & Native.ES_DISPLAY_REQUIRED) != 0;

    public static string Time(int minutes) => minutes == 0 ? L.T("никогда") : minutes % 60 == 0 ? minutes / 60 + L.T(" ч") : minutes + L.T(" мин");
    public static string LidText(int action) => action switch { 0 => L.T("ничего"), 1 => L.T("сон"), 2 => L.T("гибернация"), 3 => L.T("выключение"), _ => "?" };
}

/// <summary>Чем компьютер связан с сетью: ничем, кабелем или по Wi-Fi. Виртуальные адаптеры VPN связью не считаются.</summary>
internal static class NetState
{
    public enum Link { None, Cable, Wifi }
    public static Link Kind { get; private set; } = Link.None;
    public static int Bars { get; private set; }        // 0…4
    public static string Ssid { get; private set; } = "";
    public static string Address { get; private set; } = "";
    private static bool _busy;

    private static readonly Regex Virtual = new("virtual|vethernet|vmware|virtualbox|loopback|bluetooth|tailscale|wireguard|wintun|tap-|npcap|vpn|zerotier|netbird|^wt\\d|wsl", RegexOptions.IgnoreCase);

    public static async Task RefreshAsync()
    {
        if (_busy) return;
        _busy = true;
        try { await Task.Run(Read); }
        catch (Exception ex) { Log.Write("Состояние сети: " + ex.Message); }
        finally { _busy = false; }
    }

    private static void Read()
    {
        string cable = "", air = "";
        foreach (NetworkInterface n in NetworkInterface.GetAllNetworkInterfaces())
        {
            bool wireless = n.NetworkInterfaceType == NetworkInterfaceType.Wireless80211;
            bool wired = n.NetworkInterfaceType is NetworkInterfaceType.Ethernet or NetworkInterfaceType.GigabitEthernet or NetworkInterfaceType.Wwanpp or NetworkInterfaceType.Wwanpp2;
            if (n.OperationalStatus != OperationalStatus.Up || !(wireless || wired) || Virtual.IsMatch(n.Name + " " + n.Description) || Virtual.IsMatch(n.Description)) continue;
            IPInterfaceProperties p = n.GetIPProperties();
            if (!p.GatewayAddresses.Any(g => g.Address.ToString() is not ("0.0.0.0" or "::"))) continue;
            string ip = p.UnicastAddresses.FirstOrDefault(a => a.Address.AddressFamily == AddressFamily.InterNetwork)?.Address.ToString() ?? "IPv6";
            if (wireless) air = ip; else if (cable.Length == 0) cable = ip;
        }
        string ssid = "";
        int bars = 0;
        try
        {
            foreach (var profile in Windows.Networking.Connectivity.NetworkInformation.GetConnectionProfiles())
            {
                if (!profile.IsWlanConnectionProfile || profile.GetNetworkConnectivityLevel() == Windows.Networking.Connectivity.NetworkConnectivityLevel.None) continue;
                ssid = profile.WlanConnectionProfileDetails.GetConnectedSsid();
                bars = Math.Clamp((int)(profile.GetSignalBars() ?? 4), 1, 4);
                break;
            }
        }
        catch { }
        bool wifi = air.Length > 0 || ssid.Length > 0;
        Kind = cable.Length > 0 ? Link.Cable : wifi ? Link.Wifi : Link.None;
        Ssid = ssid;
        Bars = wifi ? Math.Max(1, bars) : 0;
        Address = cable.Length > 0 ? cable : air;
    }

    public static string Text => Kind switch { Link.Cable => L.T("сеть по кабелю"), Link.Wifi => "Wi-Fi" + (Ssid.Length > 0 ? ": " + Ssid : ""), _ => L.T("нет связи") };
}
