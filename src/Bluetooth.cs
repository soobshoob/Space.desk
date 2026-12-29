using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using Windows.Devices.Bluetooth;
using Windows.Devices.Enumeration;

namespace SpaceDesk;

[ComImport, Guid("0BD7A1BE-7A1A-44DB-8397-CC5392387B5E"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IMMDeviceCollection
{
    [PreserveSig] int GetCount(out uint count);
    [PreserveSig] int Item(uint index, [MarshalAs(UnmanagedType.Interface)] out IMMDevice device);
}

[ComImport, Guid("2A07407E-6497-4A18-9787-32F79BD0D98F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IDeviceTopology
{
    [PreserveSig] int GetConnectorCount(out uint count);
    [PreserveSig] int GetConnector(uint index, [MarshalAs(UnmanagedType.Interface)] out IConnector connector);
}

[ComImport, Guid("9C2C4058-23F5-41DE-877A-DF3AF236A09E"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IConnector
{
    [PreserveSig] int GetType(out int type);
    [PreserveSig] int GetDataFlow(out int flow);
    [PreserveSig] int ConnectTo(IntPtr other);
    [PreserveSig] int Disconnect();
    [PreserveSig] int IsConnected([MarshalAs(UnmanagedType.Bool)] out bool connected);
    [PreserveSig] int GetConnectedTo(out IntPtr other);
    [PreserveSig] int GetConnectorIdConnectedTo([MarshalAs(UnmanagedType.LPWStr)] out string id);
    [PreserveSig] int GetDeviceIdConnectedTo([MarshalAs(UnmanagedType.LPWStr)] out string id);
}

[ComImport, Guid("28F54685-06FD-11D2-B27A-00A0C9223196"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IKsControl
{
    [PreserveSig] int KsProperty(ref KSPROPERTY property, uint length, IntPtr data, uint dataLength, out uint returned);
}

[StructLayout(LayoutKind.Sequential)]
internal struct KSPROPERTY { public Guid Set; public uint Id, Flags; }

internal sealed record BtItem(string Id, string Name, bool Connected, bool Audio, string Address);

/// <summary>
/// Устройства Bluetooth: список, поиск новых, сопряжение, подключение и отключение наушников и колонок.
/// Мыши, клавиатуры и телефоны подключаются сами, когда их включают: команды для этого в Windows нет.
/// </summary>
internal static class BluetoothList
{
    public static List<BtItem> Paired { get; private set; } = new();
    public static bool Scanning => _watchers.Count > 0;
    public static int Version { get; private set; }
    public static string BusyId { get; private set; } = "";
    public static string Problem { get; private set; } = "";
    /// <summary>Вопрос при сопряжении: код для сверки (Confirm), код для ввода на устройстве (Show) или просьба ввести код (Enter).</summary>
    public static (string kind, string pin)? Question { get; private set; }

    private static readonly List<DeviceWatcher> _watchers = new();
    private static readonly Dictionary<string, DeviceInformation> _found = new();
    private static TaskCompletionSource<string?>? _answer;
    private static Dictionary<string, List<string>> _audio = new(); // адрес устройства → звуковые фильтры драйвера
    private static bool _loading;
    private static readonly string[] Properties = { "System.Devices.Aep.IsConnected", "System.Devices.Aep.DeviceAddress" };

    public static List<BtItem> Found
    {
        get { lock (_found) return _found.Values.Where(d => d.Name.Length > 0).GroupBy(d => d.Name).Select(g => g.First()).OrderBy(d => d.Name).Select(d => Item(d)).ToList(); }
    }

    private static BtItem Item(DeviceInformation d)
    {
        string address = (d.Properties.TryGetValue(Properties[1], out object? a) ? a as string ?? "" : "").Replace(":", "").ToUpperInvariant();
        bool on = d.Properties.TryGetValue(Properties[0], out object? c) && c is true;
        return new BtItem(d.Id, d.Name, on, address.Length > 0 && _audio.ContainsKey(address), address);
    }

    public static async Task LoadAsync()
    {
        if (_loading) return;
        _loading = true;
        try
        {
            _audio = await Task.Run(AudioFilters);
            var all = new List<BtItem>();
            foreach (string selector in new[] { BluetoothDevice.GetDeviceSelectorFromPairingState(true), BluetoothLEDevice.GetDeviceSelectorFromPairingState(true) })
                all.AddRange((await DeviceInformation.FindAllAsync(selector, Properties, DeviceInformationKind.AssociationEndpoint)).Select(Item));
            // Одно устройство бывает записано дважды: обычный Bluetooth и LE.
            List<BtItem> list = all.Where(i => i.Name.Length > 0).GroupBy(i => i.Name)
                .Select(g => (g.FirstOrDefault(i => i.Audio) ?? g.First()) with { Connected = g.Any(i => i.Connected) })
                .OrderByDescending(i => i.Connected).ThenBy(i => i.Name).ToList();
            if (!list.SequenceEqual(Paired)) { Paired = list; Version++; }
        }
        catch (Exception ex) { Log.Write("Bluetooth, список: " + ex.Message); }
        finally { _loading = false; }
    }

    // ---------- звук ----------

    /// <summary>Звуковые выходы Bluetooth: путь к фильтру драйвера содержит адрес устройства.</summary>
    private static Dictionary<string, List<string>> AudioFilters()
    {
        var result = new Dictionary<string, List<string>>();
        try
        {
            var enumerator = (IMMDeviceEnumerator)new MMDeviceEnumeratorObject();
            if (enumerator.EnumAudioEndpoints(2 /* вывод и ввод */, 0xF /* и отключённые */, out IntPtr memory) != 0) return result;
            var devices = (IMMDeviceCollection)Marshal.GetObjectForIUnknown(memory);
            Marshal.Release(memory);
            devices.GetCount(out uint count);
            Guid topology = typeof(IDeviceTopology).GUID;
            for (uint i = 0; i < count; i++)
            {
                if (devices.Item(i, out IMMDevice device) != 0 || device.Activate(ref topology, 23, IntPtr.Zero, out object item) != 0) continue;
                if (((IDeviceTopology)item).GetConnector(0, out IConnector connector) != 0 || connector.GetDeviceIdConnectedTo(out string id) != 0 || id == null) continue;
                var match = System.Text.RegularExpressions.Regex.Match(id, "bthenum.*?&([0-9a-f]{12})_", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
                if (!match.Success) continue;
                string address = match.Groups[1].Value.ToUpperInvariant();
                if (!result.TryGetValue(address, out var list)) result[address] = list = new();
                if (!list.Contains(id)) list.Add(id);
            }
        }
        catch (Exception ex) { Log.Write("Bluetooth, звук: " + ex.Message); }
        return result;
    }

    private static bool Ask(string filter, bool connect)
    {
        var enumerator = (IMMDeviceEnumerator)new MMDeviceEnumeratorObject();
        if (enumerator.GetDevice(filter, out IMMDevice device) != 0) return false;
        Guid control = typeof(IKsControl).GUID;
        if (device.Activate(ref control, 23, IntPtr.Zero, out object item) != 0) return false;
        // KSPROPSETID_BtAudio: 0 — подключить, 1 — отключить; оба запроса — чтение свойства.
        var property = new KSPROPERTY { Set = new Guid("7FA06C40-B8F6-4C7E-8556-E8C33A12E54D"), Id = connect ? 0u : 1u, Flags = 1 };
        return ((IKsControl)item).KsProperty(ref property, (uint)Marshal.SizeOf<KSPROPERTY>(), IntPtr.Zero, 0, out _) == 0;
    }

    public static async Task SwitchAsync(BtItem item)
    {
        if (BusyId.Length > 0) return;
        Problem = "";
        if (!item.Audio)
        {
            if (!item.Connected) Problem = item.Name + ": " + L.T("включите устройство, оно подключится само");
            Version++;
            return;
        }
        BusyId = item.Id; Version++;
        try
        {
            bool connect = !item.Connected, sent = false;
            List<string> filters = _audio.GetValueOrDefault(item.Address) ?? new();
            await Task.Run(() => { foreach (string filter in filters) try { sent |= Ask(filter, connect); } catch (Exception ex) { Log.Write("Bluetooth: " + ex.Message); } });
            Log.Write($"Bluetooth: {(connect ? "подключение" : "отключение")}, запрос {(sent ? "принят" : "не принят")}");
            // Драйвер отвечает сразу, а связь устанавливается несколько секунд.
            for (int i = 0; sent && i < 10; i++)
            {
                await Task.Delay(1000);
                await LoadAsync();
                if (Paired.FirstOrDefault(p => p.Name == item.Name)?.Connected == connect) return;
            }
            Problem = item.Name + ": " + L.T("не отвечает, проверьте, что устройство включено");
        }
        finally { BusyId = ""; Version++; }
    }

    // ---------- новые устройства ----------

    public static void StartScan()
    {
        if (Scanning) return;
        Problem = "";
        lock (_found) _found.Clear();
        foreach (string selector in new[] { BluetoothDevice.GetDeviceSelectorFromPairingState(false), BluetoothLEDevice.GetDeviceSelectorFromPairingState(false) })
            try
            {
                DeviceWatcher watcher = DeviceInformation.CreateWatcher(selector, Properties, DeviceInformationKind.AssociationEndpoint);
                watcher.Added += (_, d) => { lock (_found) _found[d.Id] = d; Version++; };
                watcher.Updated += (_, u) => { lock (_found) if (_found.TryGetValue(u.Id, out var d)) d.Update(u); Version++; };
                watcher.Removed += (_, u) => { lock (_found) _found.Remove(u.Id); Version++; };
                watcher.Start();
                _watchers.Add(watcher);
            }
            catch (Exception ex) { Log.Write("Bluetooth, поиск: " + ex.Message); }
        Version++;
    }

    public static void StopScan()
    {
        foreach (DeviceWatcher watcher in _watchers) try { watcher.Stop(); } catch { }
        _watchers.Clear();
        Version++;
    }

    public static void Answer(string? text) { Question = null; Version++; _answer?.TrySetResult(text); }

    public static async Task PairAsync(BtItem item)
    {
        DeviceInformation? device;
        lock (_found) _found.TryGetValue(item.Id, out device);
        if (device == null || BusyId.Length > 0) return;
        BusyId = item.Id; Problem = ""; Version++;
        DeviceInformationCustomPairing custom = device.Pairing.Custom;
        async void Requested(DeviceInformationCustomPairing _, DevicePairingRequestedEventArgs e)
        {
            var deferral = e.GetDeferral();
            try
            {
                if (e.PairingKind == DevicePairingKinds.ConfirmOnly) { e.Accept(); return; }
                if (e.PairingKind == DevicePairingKinds.DisplayPin) { Question = ("show", e.Pin); Version++; e.Accept(); return; }
                _answer = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
                Question = (e.PairingKind == DevicePairingKinds.ProvidePin ? "enter" : "confirm", e.Pin ?? "");
                Version++;
                string? text = await _answer.Task; // null — отказ
                if (text == null) return;
                if (e.PairingKind == DevicePairingKinds.ProvidePin) e.Accept(text); else e.Accept();
            }
            catch (Exception ex) { Log.Write("Bluetooth, сопряжение: " + ex.Message); }
            finally { deferral.Complete(); }
        }
        custom.PairingRequested += Requested;
        try
        {
            var result = await custom.PairAsync(DevicePairingKinds.ConfirmOnly | DevicePairingKinds.DisplayPin | DevicePairingKinds.ProvidePin | DevicePairingKinds.ConfirmPinMatch, DevicePairingProtectionLevel.Default);
            Log.Write("Bluetooth, сопряжение: " + result.Status);
            if (result.Status is DevicePairingResultStatus.Paired or DevicePairingResultStatus.AlreadyPaired)
            {
                lock (_found) _found.Remove(item.Id);
                StopScan();
            }
            else Problem = item.Name + ": " + L.T("сопряжение не удалось") + " (" + result.Status + ")";
        }
        catch (Exception ex) { Problem = ex.Message; Log.Write("Bluetooth, сопряжение: " + ex.Message); }
        finally { custom.PairingRequested -= Requested; Question = null; BusyId = ""; Version++; }
        await LoadAsync();
    }
}
