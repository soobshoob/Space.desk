using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Text;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.Win32;

namespace SpaceDesk;

/// <summary>
/// Значок самой программы: цветной или чёрно-белый. Готовые рисунки лежат в папке brand рядом с программой.
/// Чёрно-белый ставится и на ярлыки Space.desk: белый для тёмной панели задач, чёрный для светлой. Чужие ярлыки не трогаем.
/// </summary>
internal static class AppIcon
{
    private static string Folder => Path.Combine(AppContext.BaseDirectory, "brand");
    private static string _applied = "";
    private static bool _busy;

    public static bool Mono => App.Settings.ProgramIcon == "mono";

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)] private static extern void SHChangeNotify(int id, uint flags, string path, IntPtr nothing);

    /// <summary>Значок для интерфейса. Чёрно-белый берёт цвет текста панели.</summary>
    public static Image View(double size, bool dark)
    {
        var image = new Image { Width = size, Height = size, VerticalAlignment = VerticalAlignment.Center };
        _ = LoadAsync(image, size, dark);
        return image;
    }

    private static async Task LoadAsync(Image image, double size, bool dark)
    {
        try
        {
            string svg = File.ReadAllText(Path.Combine(Folder, Mono ? "space-desk-mono.svg" : "space-desk.svg"));
            if (Mono) svg = svg.Replace("currentColor", dark ? "#FFFFFF" : "#000000");
            var stream = new Windows.Storage.Streams.InMemoryRandomAccessStream();
            await stream.WriteAsync(Encoding.UTF8.GetBytes(svg).AsBuffer());
            stream.Seek(0);
            var source = new SvgImageSource { RasterizePixelWidth = size * 3, RasterizePixelHeight = size * 3 };
            image.Source = source;
            await source.SetSourceAsync(stream);
        }
        catch (Exception ex) { Log.Write("Значок программы: " + ex.Message); }
    }

    private static bool LightTaskbar =>
        Registry.GetValue(@"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", "SystemUsesLightTheme", 0) is int v && v != 0;

    /// <summary>Приводит значки ярлыков Space.desk к настройке и цвету панели задач. Вызывать при запуске, смене настройки и время от времени.</summary>
    public static void Apply()
    {
        try
        {
            string wanted = !Mono ? "color" : LightTaskbar ? "black" : "white";
            if (_busy || wanted == _applied) return;
            _busy = true;
            _applied = wanted;
            string? exe = Environment.ProcessPath;
            string icon = wanted == "color" ? exe + ",0" : Path.Combine(Folder, "space-desk-" + wanted + ".ico") + ",0";
            _ = Task.Run(() =>
            {
                try { if (exe != null) foreach (string link in Links()) SetIcon(link, exe, icon); }
                catch (Exception ex) { Log.Write("Значок ярлыков: " + ex.Message); }
                finally { _busy = false; }
            });
        }
        catch (Exception ex) { Log.Write("Значок программы: " + ex.Message); }
    }

    private static IEnumerable<string> Links()
    {
        string pinned = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), @"Microsoft\Internet Explorer\Quick Launch\User Pinned\TaskBar");
        foreach (string folder in new[] { Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), Environment.GetFolderPath(Environment.SpecialFolder.Programs), pinned })
            if (Directory.Exists(folder))
                foreach (string link in Directory.GetFiles(folder, "*.lnk")) yield return link;
    }

    private static void SetIcon(string path, string exe, string icon)
    {
        // Сначала только читаем: ярлык должен вести именно к этой программе.
        if (!ShellIcons.ResolveLink(path).Equals(exe, StringComparison.OrdinalIgnoreCase)) return;
        Type? type = Type.GetTypeFromProgID("WScript.Shell");
        object? shell = type == null ? null : Activator.CreateInstance(type);
        if (shell == null) return;
        object? link = null;
        try
        {
            link = type!.InvokeMember("CreateShortcut", BindingFlags.InvokeMethod, null, shell, new object[] { path });
            if (link == null) return;
            string now = link.GetType().InvokeMember("IconLocation", BindingFlags.GetProperty, null, link, null) as string ?? "";
            if (now.Equals(icon, StringComparison.OrdinalIgnoreCase) || (now is "" or ",0" && icon == exe + ",0")) return;
            link.GetType().InvokeMember("IconLocation", BindingFlags.SetProperty, null, link, new object[] { icon });
            link.GetType().InvokeMember("Save", BindingFlags.InvokeMethod, null, link, null);
            SHChangeNotify(0x2000 /* SHCNE_UPDATEITEM */, 0x0005 /* SHCNF_PATHW */, path, IntPtr.Zero);
            Log.Write("Значок ярлыка изменён: " + Path.GetFileName(path));
        }
        finally
        {
            if (link != null) Marshal.ReleaseComObject(link);
            Marshal.ReleaseComObject(shell);
        }
    }
}
