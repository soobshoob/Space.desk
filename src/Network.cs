using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace SpaceDesk;

/// <summary>Одно подключение VPN. CanSwitch = false — видим, что работает, но управляет им своя программа.</summary>
internal sealed record VpnItem(string Name, string Kind, bool On, bool CanSwitch);

/// <summary>
/// VPN: подключения, созданные в Windows, и Tailscale можно включать и выключать; остальные (WireGuard, OpenVPN и подобные) только видны,
/// когда работают.
/// </summary>
internal static class Vpn
{
    public static List<VpnItem> Items { get; private set; } = new();
    public static string Busy { get; private set; } = "";
    public static string Problem { get; private set; } = "";
    public static int Version { get; private set; }
    private static DateTime _readAt = DateTime.MinValue;
    private static bool _reading;

    private static string Tailscale => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Tailscale", "tailscale.exe");
    private static readonly Regex Known = new("VPN|WireGuard|Wintun|OpenVPN|TAP-Windows|AnyConnect|Fortinet|GlobalProtect|Nord|Proton|ZeroTier|Cisco Secure|Juniper|Pulse", RegexOptions.IgnoreCase);

    public static async Task RefreshAsync(bool force = false)
    {
        if (_reading || (!force && (DateTime.Now - _readAt).TotalSeconds < 6)) return;
        _reading = true;
        try
        {
            List<VpnItem> found = await Task.Run(Read);
            if (!found.SequenceEqual(Items)) { Items = found; Version++; }
        }
        catch (Exception ex) { Log.Write("VPN: " + ex.Message); }
        finally { _readAt = DateTime.Now; _reading = false; }
    }

    private static List<VpnItem> Read()
    {
        var list = new List<VpnItem>();
        List<NetworkInterface> up = NetworkInterface.GetAllNetworkInterfaces().Where(n => n.OperationalStatus == OperationalStatus.Up).ToList();

        // Подключения Windows записаны в телефонной книге: своей и общей для всех.
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var folder in new[] { Environment.SpecialFolder.ApplicationData, Environment.SpecialFolder.CommonApplicationData })
        {
            string book = Path.Combine(Environment.GetFolderPath(folder), @"Microsoft\Network\Connections\Pbk\rasphone.pbk");
            if (!File.Exists(book)) continue;
            foreach (string line in File.ReadLines(book))
                if (line.Length > 2 && line[0] == '[' && line[^1] == ']') names.Add(line[1..^1]);
        }
        foreach (string name in names) list.Add(new VpnItem(name, "Windows", up.Any(n => n.Name.Equals(name, StringComparison.OrdinalIgnoreCase)), true));

        if (File.Exists(Tailscale))
        {
            bool on = false;
            try
            {
                using JsonDocument status = JsonDocument.Parse(Run(Tailscale, "status --json --peers=false", 4000).output);
                on = status.RootElement.GetProperty("BackendState").GetString() == "Running";
            }
            catch { on = up.Any(n => n.Name.Contains("Tailscale", StringComparison.OrdinalIgnoreCase) && n.GetIPProperties().UnicastAddresses.Any(a => a.Address.ToString().StartsWith("100."))); }
            list.Add(new VpnItem("Tailscale", "Tailscale", on, true));
        }
        foreach (NetworkInterface n in up)
            if (!names.Contains(n.Name) && !(n.Name + n.Description).Contains("Tailscale", StringComparison.OrdinalIgnoreCase) && Known.IsMatch(n.Name + " " + n.Description))
                list.Add(new VpnItem(n.Name, n.Description, true, false));
        return list;
    }

    private static (int code, string output) Run(string file, string arguments, int wait)
    {
        using var process = Process.Start(new ProcessStartInfo(file, arguments)
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true, StandardOutputEncoding = System.Text.Encoding.UTF8,
        })!;
        Task<string> output = process.StandardOutput.ReadToEndAsync(), error = process.StandardError.ReadToEndAsync();
        if (!process.WaitForExit(wait)) { try { process.Kill(); } catch { } return (-1, ""); }
        return (process.ExitCode, output.Result + error.Result);
    }

    public static async Task SwitchAsync(VpnItem item)
    {
        if (Busy.Length > 0 || !item.CanSwitch) return;
        Busy = item.Name; Problem = ""; Version++;
        int code = -1;
        try
        {
            string name = "\"" + item.Name.Replace("\"", "") + "\"";
            code = (await Task.Run(() => item.Kind == "Tailscale"
                ? Run(Tailscale, item.On ? "down" : "up --timeout=20s", 25000)
                : Run(Path.Combine(Environment.SystemDirectory, "rasdial.exe"), item.On ? name + " /disconnect" : name, 45000))).code;
            Log.Write($"VPN ({item.Kind}): {(item.On ? "отключение" : "подключение")}, код {code}");
            if (code != 0 && !item.On)
            {
                // Нет сохранённого пароля или нужен ответ пользователя: показываем окно самой Windows (или страницу Tailscale).
                Problem = L.T("не подключилось, код ") + code;
                if (item.Kind == "Windows") Launcher.Open("ms-settings:network-vpn");
            }
        }
        catch (Exception ex) { Problem = ex.Message; Log.Write("VPN: " + ex.Message); }
        finally { Busy = ""; Version++; }
        await RefreshAsync(force: true);
    }
}

/// <summary>Вкладка «Сеть»: скорость с графиками, Wi-Fi и VPN с кнопками.</summary>
internal sealed class NetworkPage
{
    public readonly Grid Root = new() { RowSpacing = 8, VerticalAlignment = VerticalAlignment.Center };
    private readonly Border _down = Tile(), _up = Tile(), _wifi = Tile(), _vpn = Tile();
    private readonly bool _dark;
    private string _shape = "";

    public NetworkPage(bool dark)
    {
        _dark = dark;
        foreach (double height in new[] { 92.0, 50, 102 }) Root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(height) });
        var speeds = new Grid { ColumnSpacing = 8 };
        speeds.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        speeds.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        Grid.SetColumn(_up, 1);
        speeds.Children.Add(_down);
        speeds.Children.Add(_up);
        Root.Children.Add(speeds);
        Grid.SetRow(_wifi, 1);
        Root.Children.Add(_wifi);
        Grid.SetRow(_vpn, 2);
        Root.Children.Add(_vpn);
    }

    private static Border Tile() => new() { Background = Ui.Press, CornerRadius = new CornerRadius(12), Padding = new Thickness(11, 7, 11, 7) };

    public void Update()
    {
        _ = Vpn.RefreshAsync();
        Ui.Dark = _dark;
        _down.Child = Speed(L.T("Загрузка"), "↓  ", SystemInfo.DownRate, SystemInfo.DownLine);
        _up.Child = Speed(L.T("Отдача"), "↑  ", SystemInfo.UpRate, SystemInfo.UpLine);

        // Кнопки пересоздаём, только когда что-то изменилось: иначе нажатие могло бы прийтись на исчезнувшую кнопку.
        string address = Address();
        string shape = Wireless.WifiOn + "/" + Wireless.Ssid + "/" + address + "/" + Vpn.Version;
        if (shape == _shape) return;
        _shape = shape;
        _wifi.Child = Wifi(address);
        _vpn.Child = VpnList();
    }

    private StackPanel Speed(string name, string arrow, double rate, double[] line)
    {
        // Шкала — по самому большому значению за минуту, но не мельче 100 КБ/с: иначе график рисовал бы шум.
        double top = Math.Max(100 * 1024, line.Max());
        var box = new StackPanel { Spacing = 2 };
        box.Children.Add(SystemPage.Line(name, arrow + SystemInfo.Rate(rate), 13, true));
        box.Children.Add(SystemPage.Chart(line.Select(v => v < 0 ? -1 : 89 * v / top).ToArray(), _dark));
        box.Children.Add(SystemPage.Small(L.T("максимум за минуту ") + SystemInfo.Rate(Math.Max(0, line.Max()))));
        return box;
    }

    /// <summary>Адрес в местной сети: у подключения, через которое идёт интернет.</summary>
    private static string Address()
    {
        try
        {
            foreach (NetworkInterface n in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (n.OperationalStatus != OperationalStatus.Up || n.NetworkInterfaceType is not (NetworkInterfaceType.Wireless80211 or NetworkInterfaceType.Ethernet)) continue;
                IPInterfaceProperties p = n.GetIPProperties();
                if (!p.GatewayAddresses.Any(g => g.Address.AddressFamily == AddressFamily.InterNetwork && g.Address.ToString() != "0.0.0.0")) continue;
                string ip = p.UnicastAddresses.FirstOrDefault(a => a.Address.AddressFamily == AddressFamily.InterNetwork)?.Address.ToString() ?? "";
                if (ip.Length > 0) return (n.NetworkInterfaceType == NetworkInterfaceType.Ethernet ? L.T("кабель") + ", " : "") + ip;
            }
        }
        catch { }
        return "";
    }

    private static Grid Bar(UIElement left, params UIElement[] buttons)
    {
        var row = new Grid { ColumnSpacing = 8 };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.Children.Add(left);
        var right = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, VerticalAlignment = VerticalAlignment.Center };
        foreach (UIElement button in buttons) right.Children.Add(button);
        Grid.SetColumn(right, 1);
        row.Children.Add(right);
        return row;
    }

    private Grid Wifi(string address)
    {
        bool on = Wireless.WifiOn == true;
        var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        TextBlock name = Ui.Text("Wi-Fi" + (Wireless.Ssid.Length > 0 ? ": " + Wireless.Ssid : Wireless.WifiOn == null ? "" : on ? "" : ": " + L.T("выключен")), 13, true);
        name.TextTrimming = TextTrimming.CharacterEllipsis;
        text.Children.Add(name);
        text.Children.Add(SystemPage.Small(address.Length > 0 ? address : L.T("нет подключения")));
        Button nets = Ui.Pill(L.T("Сети"), false, _dark, () => Launcher.Open("ms-availablenetworks:"), 28);
        Button settings = Ui.Pill(L.T("Настройки"), false, _dark, () => Launcher.Open("ms-settings:network-status"), 28);
        if (Wireless.WifiOn == null) return Bar(text, settings);
        Button toggle = Ui.Pill(on ? L.T("Выключить") : L.T("Включить"), false, _dark, async () =>
        {
            await Wireless.SetAsync(true, !on);
            await Task.Delay(900);
            await Wireless.LoadAsync();
            Update();
        }, 28);
        return Bar(text, nets, toggle, settings);
    }

    private StackPanel VpnList()
    {
        var box = new StackPanel { Spacing = 5 };
        TextBlock title = Ui.Text(Vpn.Problem.Length > 0 ? "VPN: " + Vpn.Problem : "VPN", 13, true);
        title.TextTrimming = TextTrimming.CharacterEllipsis;
        title.VerticalAlignment = VerticalAlignment.Center;
        box.Children.Add(Bar(title, Ui.Pill(Vpn.Items.Count == 0 ? L.T("Добавить") : L.T("Настроить VPN"), false, _dark, () => Launcher.Open("ms-settings:network-vpn"), 26)));
        var rows = new StackPanel { Spacing = 4 };
        foreach (VpnItem item in Vpn.Items)
        {
            var text = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = VerticalAlignment.Center };
            text.Children.Add(new Microsoft.UI.Xaml.Shapes.Ellipse { Width = 7, Height = 7, Fill = item.On ? Ui.Good(_dark) : Ui.Line, VerticalAlignment = VerticalAlignment.Center });
            TextBlock name = Ui.Text(item.Name, 12.5);
            name.MaxWidth = 210;
            name.TextTrimming = TextTrimming.CharacterEllipsis;
            text.Children.Add(name);
            if (!item.CanSwitch) { rows.Children.Add(Bar(text, SystemPage.Small(L.T("работает")))); continue; }
            string label = Vpn.Busy == item.Name ? L.T("подождите…") : item.On ? L.T("Отключить") : L.T("Подключить");
            rows.Children.Add(Bar(text, Ui.Pill(label, item.On, _dark, () => { _ = Vpn.SwitchAsync(item); Update(); }, 25)));
        }
        if (Vpn.Items.Count == 0) rows.Children.Add(SystemPage.Small(L.T("Подключений нет. Добавьте VPN в Windows, и здесь появится кнопка.")));
        box.Children.Add(new ScrollViewer { Content = rows, Height = 58, IsTabStop = false });
        return box;
    }
}
