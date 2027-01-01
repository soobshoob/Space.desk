using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using static SpaceDesk.Native;

namespace SpaceDesk;

/// <summary>
/// Запросы в сеть, которые не ломаются, когда Windows не может узнать адрес сервера (сбой DNS у роутера, провайдера или VPN):
/// тогда адрес спрашивается напрямую у открытой службы 1.1.1.1 — так же поступают браузеры. Туда уходит только имя сервера.
/// </summary>
internal static class Net
{
    private static readonly HttpClient Plain = new() { Timeout = TimeSpan.FromSeconds(5) };
    private static readonly Dictionary<string, (System.Net.IPAddress[] list, DateTime at)> Known = new();
    private static DateTime _said;

    public static HttpClient Client(int seconds) => new(new SocketsHttpHandler { ConnectCallback = ConnectAsync }) { Timeout = TimeSpan.FromSeconds(seconds) };

    private static async System.Threading.Tasks.ValueTask<System.IO.Stream> ConnectAsync(SocketsHttpConnectionContext context, System.Threading.CancellationToken stop)
    {
        string host = context.DnsEndPoint.Host;
        System.Net.IPAddress[] list = Array.Empty<System.Net.IPAddress>();
        if (System.Net.IPAddress.TryParse(host, out System.Net.IPAddress? direct)) list = new[] { direct };
        else
        {
            try
            {
                // Windows при сбое DNS может молчать дольше, чем ждёт сам запрос, поэтому ей даётся три секунды.
                Task<System.Net.IPAddress[]> ask = System.Net.Dns.GetHostAddressesAsync(host, stop);
                if (await Task.WhenAny(ask, Task.Delay(3000, stop)) == ask) list = await ask;
            }
            catch (System.Net.Sockets.SocketException) { }
            if (list.Length == 0) list = await AskAsync(host, stop);
        }
        Exception? last = null;
        foreach (System.Net.IPAddress address in list)
        {
            var socket = new System.Net.Sockets.Socket(address.AddressFamily, System.Net.Sockets.SocketType.Stream, System.Net.Sockets.ProtocolType.Tcp) { NoDelay = true };
            try
            {
                await socket.ConnectAsync(new System.Net.IPEndPoint(address, context.DnsEndPoint.Port), stop);
                return new System.Net.Sockets.NetworkStream(socket, true);
            }
            catch (Exception ex) { socket.Dispose(); last = ex; }
        }
        throw last ?? new System.Net.Sockets.SocketException(11001); // «узел не найден»
    }

    private static async Task<System.Net.IPAddress[]> AskAsync(string host, System.Threading.CancellationToken stop)
    {
        lock (Known) if (Known.TryGetValue(host, out var known) && (DateTime.Now - known.at).TotalMinutes < 30) return known.list;
        using var request = new HttpRequestMessage(HttpMethod.Get, "https://1.1.1.1/dns-query?type=A&name=" + Uri.EscapeDataString(host));
        request.Headers.Accept.ParseAdd("application/dns-json");
        using HttpResponseMessage response = await Plain.SendAsync(request, stop);
        using JsonDocument doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(stop));
        var list = new List<System.Net.IPAddress>();
        if (doc.RootElement.TryGetProperty("Answer", out JsonElement answers))
            foreach (JsonElement answer in answers.EnumerateArray())
                if (answer.GetProperty("type").GetInt32() == 1 && System.Net.IPAddress.TryParse(answer.GetProperty("data").GetString(), out System.Net.IPAddress? address)) list.Add(address);
        if (list.Count == 0) throw new System.Net.Sockets.SocketException(11001);
        lock (Known) Known[host] = (list.ToArray(), DateTime.Now);
        if ((DateTime.Now - _said).TotalMinutes > 30) { _said = DateTime.Now; Log.Write("Сеть: Windows не нашла адрес " + host + ", он получен от службы 1.1.1.1"); }
        return list.ToArray();
    }
}

/// <summary>Город, добавленный для погоды.</summary>
public sealed class WeatherPoint
{
    public string Name { get; set; } = "";
    public string Detail { get; set; } = ""; // область, страна
    public string Country { get; set; } = ""; // код страны: по нему выбирается язык названия
    public double Latitude { get; set; }
    public double Longitude { get; set; }
}

internal sealed class Forecast
{
    public double Temp, Feels, Wind;
    public int Code;
    public List<(DateTime day, int code, double max, double min, int rain)> Days = new();
    public List<(DateTime hour, double temp, int code)> Hours = new();
    public DateTime LoadedAt;
}

/// <summary>
/// Погода для центрального поля. Данные — открытая служба Open-Meteo, ключ не нужен.
/// Первое место — основное: город из параметров или то, что определила Windows. Остальные города добавляет пользователь.
/// </summary>
internal static class Weather
{
    private static readonly HttpClient Http = Net.Client(12);
    private static readonly Dictionary<string, Forecast> Loaded = new();
    private static DateTime _retryAt = DateTime.MinValue;
    private static string _retryFor = "";
    private static bool _busy;

    public static string Problem { get; private set; } = "";
    /// <summary>Растёт при каждом изменении: по нему страница понимает, что пора перерисоваться.</summary>
    public static int Version { get; private set; }

    public static List<WeatherPoint> Places => App.Settings.WeatherPlaces;
    public static int Shown => Math.Clamp(App.Settings.WeatherShown, 0, Places.Count);
    private static bool MainKnown => App.Settings.WeatherResolved.Length > 0;
    public static string MainName => App.Settings.WeatherPlace.Length > 0 ? App.Settings.WeatherPlace : L.T("Моё место");
    public static string Place => Shown == 0 ? MainName : Places[Shown - 1].Name;

    public static string KeyOf(WeatherPoint point) => Num(point.Latitude) + "," + Num(point.Longitude);

    /// <summary>Основное место; null, пока оно не определено.</summary>
    public static WeatherPoint? Main => MainKnown ? new WeatherPoint { Name = MainName, Latitude = App.Settings.WeatherLatitude, Longitude = App.Settings.WeatherLongitude } : null;
    public static WeatherPoint? ShownPoint => Shown == 0 ? Main : Places[Shown - 1];
    public static Forecast? Of(WeatherPoint? point) => point == null ? null : Loaded.GetValueOrDefault(KeyOf(point));
    public static Forecast? Current => Of(ShownPoint);
    public static string Brief(WeatherPoint point) => Of(point) is { } f ? $"{Deg(f.Temp)}°  ·  {Describe(f.Code)}" : point.Detail;

    private static readonly HashSet<string> Loading = new();

    /// <summary>Прогноз для любого места (город из поиска), если его ещё нет или он старше двадцати минут.</summary>
    public static async Task LoadAsync(WeatherPoint point)
    {
        string key = KeyOf(point);
        if (Of(point) is { } fresh && (DateTime.Now - fresh.LoadedAt).TotalMinutes < 20) return;
        if (!Loading.Add(key)) return;
        try { Loaded[key] = await FetchAsync(key); Problem = ""; }
        catch (Exception ex) { Problem = L.T("нет связи"); Log.Write("Погода: " + ex.Message); Recall(key); await Task.Delay(5000); }
        finally { Loading.Remove(key); Version++; }
    }

    private static async Task<Forecast> FetchAsync(string key)
    {
        string json = await Http.GetStringAsync(
            "https://api.open-meteo.com/v1/forecast?latitude=" + key.Replace(",", "&longitude=") +
            "&current=temperature_2m,apparent_temperature,weather_code,wind_speed_10m&hourly=temperature_2m,weather_code" +
            "&daily=weather_code,temperature_2m_max,temperature_2m_min,precipitation_probability_max&forecast_days=7&timezone=auto");
        Forecast forecast = Parse(json);
        Keep(key, json);
        return forecast;
    }

    // Последний полученный прогноз хранится на диске: когда связи нет, показывается он с пометкой времени, а не пустое место.
    private sealed class Kept { public DateTime At { get; set; } public string Json { get; set; } = ""; }
    private static Dictionary<string, Kept>? _kept;
    private static string KeptFile => System.IO.Path.Combine(Settings.Folder, "weather.json");

    private static Dictionary<string, Kept> KeptAll()
    {
        if (_kept != null) return _kept;
        try { _kept = JsonSerializer.Deserialize<Dictionary<string, Kept>>(System.IO.File.ReadAllText(KeptFile)); } catch { }
        return _kept ??= new();
    }

    private static void Keep(string key, string json)
    {
        try
        {
            Dictionary<string, Kept> all = KeptAll();
            lock (all)
            {
                all[key] = new Kept { At = DateTime.Now, Json = json };
                foreach (string old in all.Where(p => (DateTime.Now - p.Value.At).TotalHours > 24).Select(p => p.Key).ToList()) all.Remove(old);
                System.IO.File.WriteAllText(KeptFile, JsonSerializer.Serialize(all));
            }
        }
        catch (Exception ex) { Log.Write("Погода, запись прогноза: " + ex.Message); }
    }

    /// <summary>Связи нет, а прогноза в памяти ещё нет: берётся сохранённый, если он не старше суток.</summary>
    private static void Recall(string key)
    {
        if (Loaded.ContainsKey(key)) return;
        try
        {
            Dictionary<string, Kept> all = KeptAll();
            Kept? kept;
            lock (all) all.TryGetValue(key, out kept);
            if (kept == null || (DateTime.Now - kept.At).TotalHours > 24) return;
            Forecast forecast = Parse(kept.Json);
            forecast.LoadedAt = kept.At;
            Loaded[key] = forecast;
            Log.Write("Погода: связи нет, показан прогноз от " + kept.At.ToString("dd.MM HH:mm"));
        }
        catch (Exception ex) { Log.Write("Погода, сохранённый прогноз: " + ex.Message); }
    }

    /// <summary>Пометка для прогноза, который давно не обновлялся: «данные от 14:05».</summary>
    public static string Stale(Forecast f) => (DateTime.Now - f.LoadedAt).TotalMinutes < 45 ? "" :
        L.T("нет связи") + "  ·  " + L.T("данные от ") + f.LoadedAt.ToString(f.LoadedAt.Date == DateTime.Today ? "HH:mm" : "dd.MM HH:mm");

    public static string Describe(int code) => code switch
    {
        0 => L.T("ясно"),
        1 or 2 => L.T("малооблачно"),
        3 => L.T("пасмурно"),
        45 or 48 => L.T("туман"),
        >= 51 and <= 57 => L.T("морось"),
        >= 61 and <= 67 => L.T("дождь"),
        >= 71 and <= 77 => L.T("снег"),
        >= 80 and <= 82 => L.T("ливень"),
        85 or 86 => L.T("снег"),
        >= 95 => L.T("гроза"),
        _ => L.T("облачно"),
    };

    public static string Picture(int code) => code switch
    {
        0 => "☀️",
        1 => "🌤️",
        2 => "⛅",
        3 => "☁️",
        45 or 48 => "🌫️",
        >= 51 and <= 57 => "🌦️",
        >= 61 and <= 67 or >= 80 and <= 82 => "🌧️",
        >= 71 and <= 77 or 85 or 86 => "🌨️",
        >= 95 => "⛈️",
        _ => "☁️",
    };

    /// <summary>Короткая строка для полосы.</summary>
    public static string Short => Current is { } f ? $"{Place}   {Weather.Deg(f.Temp)}°  ·  {Describe(f.Code)}" : Problem.Length > 0 ? Problem : L.T("погода загружается");

    private static string Num(double v) => v.ToString("0.###", CultureInfo.InvariantCulture);

    /// <summary>Целые градусы, без «-0».</summary>
    public static int Deg(double v) => (int)Math.Round(v, MidpointRounding.AwayFromZero);

    public static void Show(int index)
    {
        App.Settings.WeatherShown = index;
        App.Settings.Save();
        _retryAt = DateTime.MinValue;
        Version++;
        _ = UpdateAsync();
    }

    public static void Add(WeatherPoint point)
    {
        int same = Places.FindIndex(p => Math.Abs(p.Latitude - point.Latitude) < 0.02 && Math.Abs(p.Longitude - point.Longitude) < 0.02);
        if (same < 0) { Places.Add(point); same = Places.Count - 1; }
        Show(same + 1);
    }

    public static void Remove(WeatherPoint point)
    {
        int at = Places.IndexOf(point);
        if (at < 0) return;
        int shown = Shown;
        Places.RemoveAt(at);
        Show(shown == at + 1 ? 0 : shown > at + 1 ? shown - 1 : shown);
    }

    private static readonly Dictionary<string, string> Languages =
        "DE:de AT:de CH:de LI:de UA:uk RU:ru BY:be PL:pl CZ:cs SK:sk HU:hu RO:ro MD:ro BG:bg RS:sr HR:hr SI:sl BA:bs MK:mk ME:sr AL:sq GR:el CY:el TR:tr LT:lt LV:lv EE:et FI:fi SE:sv NO:no DK:da IS:is NL:nl BE:nl LU:fr FR:fr MC:fr IT:it SM:it ES:es PT:pt BR:pt MX:es AR:es CL:es CO:es PE:es VE:es EC:es UY:es PY:es BO:es CU:es CR:es PA:es GT:es HN:es NI:es SV:es DO:es GE:ka AM:hy AZ:az KZ:kk KG:ky UZ:uz TJ:tg TM:tk MN:mn IL:he SA:ar AE:ar EG:ar JO:ar LB:ar IQ:ar SY:ar KW:ar QA:ar OM:ar YE:ar MA:ar TN:ar DZ:ar LY:ar IR:fa AF:fa CN:zh TW:zh HK:zh JP:ja KR:ko TH:th VN:vi ID:id"
        .Split(' ').ToDictionary(p => p.Substring(0, 2), p => p.Substring(3));

    private static async Task<List<(long id, WeatherPoint point)>> GeocodeAsync(string name, string language, int count)
    {
        string url = "https://geocoding-api.open-meteo.com/v1/search?count=" + count + "&language=" + language + "&name=" + Uri.EscapeDataString(name.Trim());
        using JsonDocument found = JsonDocument.Parse(await Http.GetStringAsync(url));
        var list = new List<(long, WeatherPoint)>();
        if (!found.RootElement.TryGetProperty("results", out JsonElement results)) return list;
        foreach (JsonElement r in results.EnumerateArray())
        {
            string Part(string key) => r.TryGetProperty(key, out JsonElement v) ? v.GetString() ?? "" : "";
            list.Add((r.GetProperty("id").GetInt64(), new WeatherPoint
            {
                Name = Part("name"), Latitude = r.GetProperty("latitude").GetDouble(), Longitude = r.GetProperty("longitude").GetDouble(), Country = Part("country_code"),
                Detail = string.Join(", ", new[] { Part("admin1"), Part("country") }.Where(p => p.Length > 0)),
            }));
        }
        return list;
    }

    /// <summary>Поиск города по названию. Сам город называется так, как в своей стране; область и страна — на языке интерфейса.</summary>
    public static async Task<List<WeatherPoint>> SearchAsync(string name)
    {
        string own = L.English ? "en" : "uk";
        var found = await GeocodeAsync(name, own, 6);
        // Тот же запрос на языке страны возвращает те же места, но с местными названиями.
        await Task.WhenAll(found.Select(f => Languages.GetValueOrDefault(f.point.Country, "en")).Distinct().Where(l => l != own).Select(async language =>
        {
            try
            {
                var local = (await GeocodeAsync(name, language, 20)).ToDictionary(l => l.id, l => l.point.Name);
                foreach (var (id, point) in found)
                    if (Languages.GetValueOrDefault(point.Country, "en") == language && local.TryGetValue(id, out string? native) && native.Length > 0) point.Name = native;
            }
            catch (Exception ex) { Log.Write("Погода, местные названия: " + ex.Message); }
        }));
        return found.Select(f => f.point).ToList();
    }

    /// <summary>Местное название города, который стоит в этой точке; пусто — рядом городов нет.</summary>
    private static async Task<(string name, string country)> NativeAsync(double latitude, double longitude)
    {
        var (name, country) = await Task.Run(() => Nearest(latitude, longitude));
        if (name.Length == 0) return ("", "");
        try
        {
            var local = (await GeocodeAsync(name, Languages.GetValueOrDefault(country, "en"), 20)).Select(l => l.point)
                .Where(p => Distance(p.Latitude, p.Longitude, latitude, longitude) < 30).OrderBy(p => Distance(p.Latitude, p.Longitude, latitude, longitude) > 12).FirstOrDefault();
            if (local != null) name = local.Name;
        }
        catch { }
        return (name, country);
    }

    /// <summary>Города, добавленные раньше, были записаны в переводе: один раз возвращаем им собственные названия.</summary>
    private static async Task RenameAsync()
    {
        List<WeatherPoint> old = Places.Where(p => p.Country.Length == 0).ToList();
        foreach (WeatherPoint point in old)
        {
            var (name, country) = await NativeAsync(point.Latitude, point.Longitude);
            if (name.Length > 0) point.Name = name;
            point.Country = country.Length > 0 ? country : "-";
        }
        if (old.Count > 0) App.Settings.Save();
    }

    /// <summary>Обновляет показанный город, если данные старше двадцати минут. Вызывать можно часто.</summary>
    public static async Task UpdateAsync(bool force = false)
    {
        if (_busy) return;
        Settings s = App.Settings;
        string wanted = s.WeatherCity.Trim().ToLowerInvariant() + "/" + Shown;
        if (!force && wanted == _retryFor && DateTime.Now < _retryAt) return;
        if (!force && (Shown > 0 || (MainKnown && s.WeatherPlace.Length > 0)) && Current is { } fresh && (DateTime.Now - fresh.LoadedAt).TotalMinutes < 20) return;
        _busy = true;
        _retryFor = wanted;
        _retryAt = DateTime.Now.AddMinutes(2);
        try
        {
            if (Shown == 0 && !await ResolveMainAsync()) { Version++; return; }
            WeatherPoint? point = ShownPoint;
            if (point == null) return;
            Loaded[KeyOf(point)] = await FetchAsync(KeyOf(point));
            await RenameAsync();
            Problem = "";
        }
        catch (Exception ex)
        {
            Problem = L.T("нет связи");
            Log.Write("Погода: " + ex.Message);
            if (ShownPoint is { } shown) Recall(KeyOf(shown)); // место известно, а прогноз получить не удалось
        }
        finally { _busy = false; Version++; }
    }

    private static Forecast Parse(string json)
    {
        using JsonDocument doc = JsonDocument.Parse(json);
        JsonElement current = doc.RootElement.GetProperty("current");
        var f = new Forecast
        {
            Temp = current.GetProperty("temperature_2m").GetDouble(),
            Feels = current.GetProperty("apparent_temperature").GetDouble(),
            Code = current.GetProperty("weather_code").GetInt32(),
            Wind = current.GetProperty("wind_speed_10m").GetDouble(),
            LoadedAt = DateTime.Now,
        };
        // В конце недели отдельные значения бывают пустыми.
        static double Number(JsonElement v) => v.ValueKind == JsonValueKind.Number ? v.GetDouble() : 0;
        static DateTime Time(JsonElement v) => DateTime.Parse(v.GetString()!, CultureInfo.InvariantCulture);
        JsonElement daily = doc.RootElement.GetProperty("daily"), days = daily.GetProperty("time");
        for (int i = 0; i < days.GetArrayLength(); i++)
            f.Days.Add((Time(days[i]), (int)Number(daily.GetProperty("weather_code")[i]), Number(daily.GetProperty("temperature_2m_max")[i]),
                Number(daily.GetProperty("temperature_2m_min")[i]), (int)Number(daily.GetProperty("precipitation_probability_max")[i])));
        DateTime now = Time(current.GetProperty("time")); // время того города, а не этого компьютера
        JsonElement hourly = doc.RootElement.GetProperty("hourly"), hours = hourly.GetProperty("time");
        for (int i = 0; i < hours.GetArrayLength() && f.Hours.Count < 8; i++)
        {
            DateTime hour = Time(hours[i]);
            if (hour <= now || (f.Hours.Count > 0 && (hour - f.Hours[^1].hour).TotalHours < 3)) continue;
            f.Hours.Add((hour, Number(hourly.GetProperty("temperature_2m")[i]), (int)Number(hourly.GetProperty("weather_code")[i])));
        }
        return f;
    }

    /// <summary>Основное место: город из параметров, иначе то, что разрешила определить Windows.</summary>
    private static async Task<bool> ResolveMainAsync()
    {
        Settings s = App.Settings;
        string key = s.WeatherCity.Trim().ToLowerInvariant();
        if (key.Length > 0 && s.WeatherResolved != key)
        {
            WeatherPoint? first = (await SearchAsync(s.WeatherCity)).FirstOrDefault();
            if (first == null) { Problem = L.T("город не найден"); return false; }
            s.WeatherLatitude = first.Latitude;
            s.WeatherLongitude = first.Longitude;
            s.WeatherPlace = first.Name;
            s.WeatherResolved = key;
            s.Save();
        }
        else if (key.Length == 0 && s.WeatherResolved != "auto")
        {
            if (s.WallpaperHasPlace) { s.WeatherLatitude = s.WallpaperLatitude; s.WeatherLongitude = s.WallpaperLongitude; }
            else
            {
                var access = await Windows.Devices.Geolocation.Geolocator.RequestAccessAsync();
                if (access != Windows.Devices.Geolocation.GeolocationAccessStatus.Allowed) { Problem = L.T("укажите город в параметрах"); return false; }
                var position = await new Windows.Devices.Geolocation.Geolocator().GetGeopositionAsync();
                s.WeatherLatitude = Math.Round(position.Coordinate.Point.Position.Latitude, 2);
                s.WeatherLongitude = Math.Round(position.Coordinate.Point.Position.Longitude, 2);
            }
            s.WeatherPlace = "";
            s.WeatherResolved = "auto";
            s.Save();
        }
        if (s.WeatherPlace.Length == 0)
        {
            // Ближайший город берём из списка внутри программы, а наружу уходит только его название, без координат.
            var (name, _) = await NativeAsync(s.WeatherLatitude, s.WeatherLongitude);
            if (name.Length > 0) { s.WeatherPlace = name; s.Save(); }
        }
        return true;
    }

    private static double Distance(double la1, double lo1, double la2, double lo2)
    {
        double y = (la1 - la2) * 111.2, x = (lo1 - lo2) * 111.2 * Math.Cos(la1 * Math.PI / 180);
        return Math.Sqrt(x * x + y * y);
    }

    /// <summary>Ближайший город из списка GeoNames (от 10 тысяч жителей). Крупному городу небольшая фора перед пригородом.</summary>
    private static (string name, string country) Nearest(double latitude, double longitude)
    {
        try
        {
            using var file = System.IO.File.OpenRead(System.IO.Path.Combine(AppContext.BaseDirectory, "data", "cities.tsv.gz"));
            using var reader = new System.IO.StreamReader(new System.IO.Compression.GZipStream(file, System.IO.Compression.CompressionMode.Decompress));
            string best = "", country = "";
            double score = 40;
            while (reader.ReadLine() is { } line)
            {
                string[] p = line.Split('\t');
                if (p.Length < 5) continue;
                double la = double.Parse(p[2], CultureInfo.InvariantCulture);
                if (Math.Abs(la - latitude) > 0.5) continue;
                double km = Distance(la, double.Parse(p[3], CultureInfo.InvariantCulture), latitude, longitude);
                double value = km - 1.5 * Math.Log10(Math.Max(1, double.Parse(p[4], CultureInfo.InvariantCulture)));
                if (value < score) { score = value; best = p[0]; country = p[1]; }
            }
            return (best, country);
        }
        catch (Exception ex) { Log.Write("Погода, список городов: " + ex.Message); return ("", ""); }
    }
}

/// <summary>Вкладка «Погода»: города, сейчас, ближайшие сутки и неделя.</summary>
internal sealed class WeatherPage
{
    public readonly Grid Root = new() { Background = Ui.Clear };
    private readonly bool _dark;
    private int _version = -1;

    private readonly WeatherPoint? _point; // задан — показываем только этот город, без выбора

    public WeatherPage(bool dark, WeatherPoint? point = null) { _dark = dark; _point = point; }

    public void Update()
    {
        if (_point != null) _ = Weather.LoadAsync(_point); else _ = Weather.UpdateAsync();
        if (_version == Weather.Version) return;
        _version = Weather.Version;
        Ui.Dark = _dark;
        Root.Children.Clear();
        var box = new StackPanel { Spacing = 9, VerticalAlignment = VerticalAlignment.Center };
        if (_point == null) box.Children.Add(Cities());
        else
        {
            box.Children.Add(Ui.Text(_point.Name, 18, true));
            if (_point.Detail.Length > 0) box.Children.Add(Ui.Text(_point.Detail, 12, false, 0.6));
        }
        if ((_point == null ? Weather.Current : Weather.Of(_point)) is { } f)
        {
            box.Children.Add(Now(f));
            if (Weather.Stale(f) is { Length: > 0 } stale) box.Children.Add(Ui.Text(stale, 11.5, false, 0.55));
            box.Children.Add(Hours(f));
            box.Children.Add(Week(f));
        }
        else box.Children.Add(Ui.Text(_point == null ? Weather.Short : Weather.Problem.Length > 0 ? Weather.Problem : L.T("погода загружается"), 13, false, 0.7));
        Root.Children.Add(box);
    }

    private Grid Cities()
    {
        var row = new Grid { ColumnSpacing = 6 };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var chips = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        for (int i = 0; i <= Weather.Places.Count; i++)
        {
            int index = i;
            chips.Children.Add(Ui.Pill(i == 0 ? Weather.MainName : Weather.Places[i - 1].Name, i == Weather.Shown, _dark, () => { Weather.Show(index); Update(); }, 26));
        }
        row.Children.Add(new ScrollViewer
        {
            Content = chips, HorizontalScrollMode = ScrollMode.Enabled, HorizontalScrollBarVisibility = ScrollBarVisibility.Hidden,
            VerticalScrollMode = ScrollMode.Disabled, VerticalScrollBarVisibility = ScrollBarVisibility.Disabled, IsTabStop = false,
        });
        Button add = Ui.Pill(L.T("+ город"), false, _dark, () => App.TopBar?.OpenCities(), 26);
        Grid.SetColumn(add, 1);
        row.Children.Add(add);
        return row;
    }

    private static TextBlock Emoji(int code, double size) => new() { Text = Weather.Picture(code), FontSize = size, FontFamily = new FontFamily("Segoe UI Emoji"), HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };

    private static StackPanel Now(Forecast f)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12 };
        row.Children.Add(Emoji(f.Code, 26));
        row.Children.Add(Ui.Text($"{Weather.Deg(f.Temp)}°", 28, true));
        var side = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        side.Children.Add(Ui.Text(Weather.Describe(f.Code) + ", " + L.T("ощущается как ") + $"{Weather.Deg(f.Feels)}°", 12.5, true));
        side.Children.Add(Ui.Text($"{L.T("ветер ")}{f.Wind:0} {L.T("км/ч")}" + (f.Days.Count > 0 ? $"  ·  {L.T("осадки ")}{f.Days[0].rain} %" : ""), 12, false, 0.7));
        row.Children.Add(side);
        return row;
    }

    private static Grid Columns(int count)
    {
        var grid = new Grid();
        for (int i = 0; i < count; i++) grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        return grid;
    }

    private static TextBlock Centered(string text, double size, bool bold, double opacity)
    {
        TextBlock block = Ui.Text(text, size, bold, opacity);
        block.HorizontalAlignment = HorizontalAlignment.Center;
        return block;
    }

    private static Grid Hours(Forecast f)
    {
        Grid grid = Columns(Math.Max(1, f.Hours.Count));
        for (int i = 0; i < f.Hours.Count; i++)
        {
            var (hour, temp, code) = f.Hours[i];
            var cell = new StackPanel { Spacing = 0 };
            cell.Children.Add(Centered(hour.ToString("HH:mm"), 10.5, false, 0.55));
            cell.Children.Add(Centered($"{Weather.Deg(temp)}°", 12.5, true, 0.95));
            ToolTipService.SetToolTip(cell, Weather.Describe(code));
            Grid.SetColumn(cell, i);
            grid.Children.Add(cell);
        }
        return grid;
    }

    private static Border Week(Forecast f)
    {
        Grid grid = Columns(Math.Max(1, f.Days.Count));
        var culture = CultureInfo.GetCultureInfo(L.English ? "en-GB" : "uk-UA");
        for (int i = 0; i < f.Days.Count; i++)
        {
            var (day, code, max, min, rain) = f.Days[i];
            var cell = new StackPanel { Spacing = 1, Background = Ui.Clear };
            cell.Children.Add(Centered(i == 0 ? L.T("сегодня") : day.ToString("ddd d", culture), 10.5, i == 0, i == 0 ? 1 : 0.65));
            cell.Children.Add(Emoji(code, 19));
            cell.Children.Add(Centered($"{Weather.Deg(max)}°", 13, true, 1));
            cell.Children.Add(Centered($"{Weather.Deg(min)}°", 11.5, false, 0.6));
            ToolTipService.SetToolTip(cell, Weather.Describe(code) + ", " + L.T("осадки ") + rain + " %");
            Grid.SetColumn(cell, i);
            grid.Children.Add(cell);
        }
        return new Border { Background = Ui.Press, CornerRadius = new CornerRadius(12), Padding = new Thickness(4, 7, 4, 7), Child = grid };
    }
}

/// <summary>Окно «Города»: найти и добавить город для погоды, убрать лишний.</summary>
internal sealed class CitiesPopup : GlassPopup
{
    private readonly StackPanel _list = new() { Spacing = 2 };
    private TextBox _input = new();
    private RECT _anchor;
    private int _query;

    public void Toggle(RECT anchor, bool dark)
    {
        if (!BeginToggle(dark)) return;
        _anchor = anchor;
        Ui.Dark = dark;
        (_list.Parent as ScrollViewer)?.ClearValue(ContentControl.ContentProperty);
        var panel = new StackPanel { Spacing = 10, Padding = new Thickness(14) };
        panel.Children.Add(Ui.Text(L.T("Города для погоды"), 16, true));
        _input = new TextBox { PlaceholderText = L.T("Название города"), FontSize = 14 };
        _input.TextChanged += (_, _) => _ = SearchAsync(dark);
        _input.Loaded += (_, _) => _input.Focus(FocusState.Programmatic);
        panel.Children.Add(_input);
        panel.Children.Add(new ScrollViewer { Height = 250, Content = _list, IsTabStop = false });
        TextBlock note = Ui.Text(L.T("Выбранный город виден и в полосе. Основное место меняется в параметрах, вкладка «Полоса»."), 12, false, 0.6);
        note.TextWrapping = TextWrapping.Wrap;
        panel.Children.Add(note);
        ShowSaved(dark);
        Present(panel, 340, 400, (w, h) => Below(_anchor, w, h, center: true), dark);
    }

    private void ShowSaved(bool dark)
    {
        Ui.Dark = dark;
        _list.Children.Clear();
        _list.Children.Add(Ui.Row("\uE819", Weather.MainName, Weather.Shown == 0 ? L.T("показан") : L.T("основное"), () => { Weather.Show(0); HidePopup(); }));
        foreach (WeatherPoint point in Weather.Places.ToList())
        {
            var row = new Grid { ColumnSpacing = 4 };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            int index = Weather.Places.IndexOf(point) + 1;
            row.Children.Add(Ui.Row("\uE707", point.Name, Weather.Shown == index ? L.T("показан") : "", () => { Weather.Show(index); HidePopup(); }));
            Button remove = Ui.Flat(Ui.Icon("\uE711", 11), () => { Weather.Remove(point); ShowSaved(dark); }, 10, 9, 8);
            ToolTipService.SetToolTip(remove, L.T("Убрать город"));
            Grid.SetColumn(remove, 1);
            row.Children.Add(remove);
            _list.Children.Add(row);
        }
    }

    private async Task SearchAsync(bool dark)
    {
        int mine = ++_query;
        string text = _input.Text.Trim();
        if (text.Length < 2) { ShowSaved(dark); return; }
        await Task.Delay(300); // ждём, пока допишут
        if (mine != _query) return;
        List<WeatherPoint> found;
        string problem = L.T("город не найден");
        try { found = await Weather.SearchAsync(text); }
        catch { found = new(); problem = L.T("нет связи"); }
        if (mine != _query || !IsOpen) return;
        Ui.Dark = dark;
        _list.Children.Clear();
        foreach (WeatherPoint point in found) _list.Children.Add(Ui.Row("\uE710", point.Name, point.Detail, () => { Weather.Add(point); HidePopup(); }));
        if (found.Count == 0) _list.Children.Add(Ui.Text(problem, 13, false, 0.7));
    }
}

[ComImport, Guid("C02216F6-8C67-4B5B-9D00-D008E73E0064"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IAudioMeterInformation
{
    [PreserveSig] int GetPeakValue(out float peak);
}

/// <summary>Текущий уровень звука на устройстве вывода: по нему двигаются «волны» рядом с названием песни.</summary>
internal static class AudioLevel
{
    private static IAudioMeterInformation? _meter;
    private static DateTime _triedAt = DateTime.MinValue;

    public static float Peak()
    {
        try
        {
            if (_meter == null)
            {
                if ((DateTime.Now - _triedAt).TotalSeconds < 5) return 0;
                _triedAt = DateTime.Now;
                var enumerator = (IMMDeviceEnumerator)new MMDeviceEnumeratorObject();
                if (enumerator.GetDefaultAudioEndpoint(0, 1, out IMMDevice device) != 0 || device == null) return 0;
                Guid iid = typeof(IAudioMeterInformation).GUID;
                if (device.Activate(ref iid, 23, IntPtr.Zero, out object result) != 0) return 0;
                _meter = result as IAudioMeterInformation;
                if (_meter == null) return 0;
            }
            if (_meter.GetPeakValue(out float peak) != 0) { _meter = null; return 0; }
            return Math.Clamp(peak, 0, 1);
        }
        catch { _meter = null; return 0; }
    }
}

/// <summary>Переключатель окон по Alt+Tab в стиле оболочки: уменьшенные живые окна, выбор — пока удерживается Alt.</summary>
internal sealed class AltTabPopup : GlassPopup
{
    [StructLayout(LayoutKind.Sequential)]
    private struct THUMBNAIL
    {
        public uint dwFlags;
        public RECT rcDestination, rcSource;
        public byte opacity;
        [MarshalAs(UnmanagedType.Bool)] public bool fVisible;
        [MarshalAs(UnmanagedType.Bool)] public bool fSourceClientAreaOnly;
    }

    [DllImport("dwmapi.dll")] private static extern int DwmRegisterThumbnail(IntPtr destination, IntPtr source, out IntPtr thumbnail);
    [DllImport("dwmapi.dll")] private static extern int DwmUnregisterThumbnail(IntPtr thumbnail);
    [DllImport("dwmapi.dll")] private static extern int DwmQueryThumbnailSourceSize(IntPtr thumbnail, out SIZE size);
    [DllImport("dwmapi.dll")] private static extern int DwmUpdateThumbnailProperties(IntPtr thumbnail, ref THUMBNAIL properties);

    private const double TileWidth = 216, ThumbHeight = 124, TitleHeight = 34, Pad = 12, Gap = 8;
    private readonly List<IntPtr> _thumbnails = new();
    private readonly List<Border> _tiles = new();
    private List<WinInfo> _windows = new();
    private int _selected;
    private bool _dark;

    public AltTabPopup() { Radius = 22; }

    public void Step(int direction)
    {
        if (!IsOpen) { Open(direction); return; }
        if (_windows.Count == 0) return;
        _selected = ((_selected + direction) % _windows.Count + _windows.Count) % _windows.Count;
        Highlight();
    }

    public void Commit()
    {
        if (!IsOpen) return;
        IntPtr target = _selected >= 0 && _selected < _windows.Count ? _windows[_selected].Hwnd : IntPtr.Zero;
        HidePopup();
        if (target == IntPtr.Zero) return;
        WindowTracker.Activate(target);
    }

    public void Cancel() { if (IsOpen) HidePopup(); }

    private void Highlight()
    {
        for (int i = 0; i < _tiles.Count; i++)
        {
            _tiles[i].Background = i == _selected ? Ui.Ink(_dark) : Ui.Clear;
            if (_tiles[i].Tag is TextBlock label) label.Foreground = i == _selected ? Ui.Paper(_dark) : Ui.Ink(_dark);
        }
    }

    private void Open(int direction)
    {
        // Монитор с курсором; окно сразу переносится туда — от монитора зависит масштаб.
        GetCursorPos(out POINT cursor);
        IntPtr monitor = MonitorFromPoint(cursor, 2);
        RECT work = InfoOf(monitor).rcWork;
        if (MonitorFromWindow(Hwnd, 2) != monitor)
            SetWindowPos(Hwnd, IntPtr.Zero, work.Left + 20, work.Top + 20, 0, 0, SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE);
        double scale = Scale;

        int columns = Math.Clamp((int)((work.Width / scale - 80) / (TileWidth + Gap)), 1, 6);
        _windows = WindowTracker.Snapshot().Take(columns * 3).ToList();
        if (_windows.Count == 0) return;
        _selected = direction > 0 ? Math.Min(1, _windows.Count - 1) : _windows.Count - 1;
        _dark = App.Dock?.IsDark ?? true;
        Ui.Dark = _dark;

        int cols = Math.Min(columns, _windows.Count), rows = (_windows.Count + cols - 1) / cols;
        double tileHeight = TitleHeight + ThumbHeight;
        double width = Pad * 2 + cols * TileWidth + (cols - 1) * Gap, height = Pad * 2 + rows * tileHeight + (rows - 1) * Gap;
        int w = (int)Math.Ceiling(width * scale), h = (int)Math.Ceiling(height * scale);
        int x = work.Left + (work.Width - w) / 2, y = work.Top + (work.Height - h) / 2;
        var rect = new RECT { Left = x, Top = y, Right = x + w, Bottom = y + h };

        var canvas = new Canvas { Width = width, Height = height };
        _tiles.Clear();
        for (int i = 0; i < _windows.Count; i++)
        {
            WinInfo window = _windows[i];
            var head = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Margin = new Thickness(10, 7, 10, 0), VerticalAlignment = VerticalAlignment.Top };
            var icon = new Image { Width = 18, Height = 18 };
            if (WindowIcons.For(window.Key) is { } own) icon.Source = own;
            else _ = Ui.LoadIconAsync(icon, window.Aumid.Length > 0 ? @"shell:AppsFolder\" + window.Aumid : window.ExePath, 64);
            head.Children.Add(icon);
            TextBlock label = Ui.Text(window.Title, 12.5, false, 1);
            label.MaxWidth = TileWidth - 54;
            head.Children.Add(label);
            var tile = new Border { Width = TileWidth, Height = tileHeight, CornerRadius = new CornerRadius(14), Child = head, Tag = label };
            int index = i;
            tile.Tapped += (_, _) => { _selected = index; Commit(); };
            Canvas.SetLeft(tile, Pad + (i % cols) * (TileWidth + Gap));
            Canvas.SetTop(tile, Pad + (i / cols) * (tileHeight + Gap));
            canvas.Children.Add(tile);
            _tiles.Add(tile);
        }
        Highlight();

        HoldUntil = DateTime.Now.AddHours(1); // закрывается только отпусканием Alt, Esc или выбором
        PresentPassive(canvas, rect, _dark);

        for (int i = 0; i < _windows.Count; i++)
        {
            if (DwmRegisterThumbnail(Hwnd, _windows[i].Hwnd, out IntPtr thumbnail) != 0 || thumbnail == IntPtr.Zero) continue;
            _thumbnails.Add(thumbnail);
            DwmQueryThumbnailSourceSize(thumbnail, out SIZE source);
            double areaW = (TileWidth - 16) * scale, areaH = (ThumbHeight - 10) * scale;
            double k = source.cx > 0 && source.cy > 0 ? Math.Min(areaW / source.cx, areaH / source.cy) : 1;
            int tw = (int)Math.Max(1, source.cx * k), th = (int)Math.Max(1, source.cy * k);
            int left = (int)((Pad + (i % cols) * (TileWidth + Gap) + 8) * scale + (areaW - tw) / 2);
            int top = (int)((Pad + (i / cols) * (tileHeight + Gap) + TitleHeight) * scale + (areaH - th) / 2);
            var properties = new THUMBNAIL
            {
                dwFlags = 0x1 | 0x4 | 0x8,
                rcDestination = new RECT { Left = left, Top = top, Right = left + tw, Bottom = top + th },
                opacity = 255,
                fVisible = true,
            };
            DwmUpdateThumbnailProperties(thumbnail, ref properties);
        }
    }

    protected override void OnHidden()
    {
        foreach (IntPtr thumbnail in _thumbnails) DwmUnregisterThumbnail(thumbnail);
        _thumbnails.Clear();
    }
}

/// <summary>Меню по правой кнопке на «Пуске»: системные инструменты, как в меню Win+X. Строки появляются по одной.</summary>
internal sealed class SystemMenuPopup : GlassPopup
{
    public void Toggle(RECT button, bool dark)
    {
        if (!BeginToggle(dark)) return;
        (string glyph, string title, Action run)[] items =
        {
            ("\uE71D", L.T("Установленные приложения"), () => Launcher.Open("ms-settings:appsfeatures")),
            ("\uE7E8", L.T("Управление электропитанием"), () => Launcher.Open("ms-settings:powersleep")),
            ("\uE7BA", L.T("Просмотр событий"), () => Launcher.Open("eventvwr.msc")),
            ("\uE770", L.T("О системе"), () => Launcher.Open("ms-settings:about")),
            ("\uE772", L.T("Диспетчер устройств"), () => Launcher.Open("devmgmt.msc")),
            ("\uE774", L.T("Сетевые подключения"), () => Launcher.Open("ms-settings:network")),
            ("\uEDA2", L.T("Управление дисками"), () => Launcher.Open("diskmgmt.msc")),
            ("\uE977", L.T("Управление компьютером"), () => Launcher.Open("compmgmt.msc")),
            ("\uE756", L.T("Терминал"), () => Launcher.Open("wt.exe")),
            ("\uE7EF", L.T("Терминал (администратор)"), () =>
            {
                _ = Task.Run(() =>
                {
                    try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("wt.exe") { UseShellExecute = true, Verb = "runas" }); }
                    catch (Exception ex) { Log.Write("Терминал от администратора: " + ex.Message); }
                });
            }),
            ("\uE9D9", L.T("Диспетчер задач"), () => Launcher.Open("taskmgr.exe")),
            ("\uE713", L.T("Параметры Windows"), () => Launcher.Open("ms-settings:")),
            ("\uEC50", L.T("Файловый менеджер"), () => Launcher.OpenFileManager()),
            ("\uE721", L.T("Поиск"), () => App.Spotlight.Toggle()),
            ("\uE768", L.T("Выполнить"), () => Launcher.Open("explorer.exe", "shell:::{2559a1f2-21d7-11d4-bdaf-00c04f60b9f0}")),
            ("\uE8FC", L.T("Рабочий стол"), () => Launcher.Open("explorer.exe", "shell:::{3080F90D-D7AD-11D9-BD98-0000947B0257}")),
        };

        var panel = new StackPanel { Spacing = 0, Padding = new Thickness(8) };
        for (int i = 0; i < items.Length; i++)
        {
            var (glyph, title, run) = items[i];
            Button row = Ui.Row(glyph, title, "", () => { HidePopup(); run(); });
            panel.Children.Add(row);
            if (i == 1 || i == 7 || i == 10 || i == 12) panel.Children.Add(Ui.Divider());
            // Строки появляются по одной, снизу вверх от кнопки.
            Ui.Slide(row, 0, 10, 0, 0, 0, 1, 160, (items.Length - 1 - i) * 18);
        }
        int gap = (int)(14 * Scale);
        Present(panel, 290, 660, (w, h) =>
        {
            RECT work = WorkArea;
            int x = Math.Clamp(button.Left, work.Left + 8, Math.Max(work.Left + 8, work.Right - w - 8));
            int bottom = button.Top - gap;
            return new RECT { Left = x, Top = bottom - h, Right = x + w, Bottom = bottom };
        }, dark);
    }
}
