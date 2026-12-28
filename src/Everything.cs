using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace SpaceDesk;

/// <summary>
/// Поиск файлов через программу Everything (voidtools), если она запущена: тот же мгновенный поиск по всем дискам.
/// Обмен — её штатным способом: запрос и ответ передаются сообщениями WM_COPYDATA, отдельные библиотеки не нужны.
/// </summary>
internal static class EverythingClient
{
    [StructLayout(LayoutKind.Sequential)]
    private struct COPYDATASTRUCT { public IntPtr dwData; public int cbData; public IntPtr lpData; }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr SendMessageTimeoutW(IntPtr hwnd, uint msg, IntPtr wParam, ref COPYDATASTRUCT lParam, uint flags, uint timeout, out IntPtr result);

    private const uint WM_COPYDATA = 0x004A;
    private const int ReplyBase = 0x5344_0000; // метка наших ответов, младшие разряды — номер запроса
    private static readonly object Gate = new();
    private static IntPtr _replyWindow;
    private static int _counter;
    private static int _waitingFor;
    private static List<(string path, bool isDir)>? _answer;
    private static readonly ManualResetEventSlim Arrived = new(false);

    /// <summary>Окно оболочки, которому Everything пришлёт ответ.</summary>
    public static void Attach(IntPtr window) => _replyWindow = window;

    private static IntPtr Find()
    {
        IntPtr hwnd = Native.FindWindow("EVERYTHING_TASKBAR_NOTIFICATION", null);
        if (hwnd == IntPtr.Zero) hwnd = Native.FindWindow("EVERYTHING_TASKBAR_NOTIFICATION_(1.5a)", null);
        return hwnd;
    }

    public static bool Available => _replyWindow != IntPtr.Zero && Find() != IntPtr.Zero;

    /// <summary>Вызывать из фонового потока. null — Everything не ответила.</summary>
    /// <summary>Сколько всего результатов у последнего запроса (а не сколько вернулось).</summary>
    public static int LastTotal { get; private set; }

    public static List<(string path, bool isDir)>? Query(string text, int max, int offset = 0)
    {
        IntPtr everything = Find();
        if (everything == IntPtr.Zero || _replyWindow == IntPtr.Zero) return null;
        lock (Gate)
        {
            int id = ReplyBase | (Interlocked.Increment(ref _counter) & 0xFFFF);
            _waitingFor = id;
            _answer = null;
            Arrived.Reset();

            // EVERYTHING_IPC_QUERYW: окно ответа, метка ответа, флаги, смещение, сколько результатов, строка запроса
            byte[] query = Encoding.Unicode.GetBytes(text + "\0");
            int size = 20 + query.Length;
            IntPtr buffer = Marshal.AllocHGlobal(size);
            try
            {
                Marshal.WriteInt32(buffer, 0, unchecked((int)_replyWindow.ToInt64()));
                Marshal.WriteInt32(buffer, 4, id);
                Marshal.WriteInt32(buffer, 8, 0);
                Marshal.WriteInt32(buffer, 12, offset);
                Marshal.WriteInt32(buffer, 16, max);
                Marshal.Copy(query, 0, buffer + 20, query.Length);
                var data = new COPYDATASTRUCT { dwData = new IntPtr(2) /* EVERYTHING_IPC_COPYDATAQUERYW */, cbData = size, lpData = buffer };
                SendMessageTimeoutW(everything, WM_COPYDATA, _replyWindow, ref data, 0x0002 /* SMTO_ABORTIFHUNG */, 800, out IntPtr accepted);
                if (accepted == IntPtr.Zero) return null;
            }
            finally { Marshal.FreeHGlobal(buffer); }

            return Arrived.Wait(1500) ? _answer : null;
        }
    }

    /// <summary>Вызывается из оконной процедуры оболочки. true — сообщение было ответом Everything.</summary>
    public static bool OnCopyData(IntPtr lParam)
    {
        try
        {
            var data = Marshal.PtrToStructure<COPYDATASTRUCT>(lParam);
            int id = unchecked((int)data.dwData.ToInt64());
            if ((id & unchecked((int)0xFFFF0000)) != ReplyBase) return false;
            if (id != _waitingFor || data.cbData < 28) return true; // ответ на устаревший запрос

            // EVERYTHING_IPC_LISTW: семь чисел, затем по три числа на результат (флаги, смещение имени, смещение папки)
            int count = Marshal.ReadInt32(data.lpData, 20);
            LastTotal = Marshal.ReadInt32(data.lpData, 8);
            var list = new List<(string, bool)>(count);
            for (int i = 0; i < count; i++)
            {
                int item = 28 + i * 12;
                if (item + 12 > data.cbData) break;
                int flags = Marshal.ReadInt32(data.lpData, item);
                int nameAt = Marshal.ReadInt32(data.lpData, item + 4), folderAt = Marshal.ReadInt32(data.lpData, item + 8);
                if (nameAt <= 0 || folderAt <= 0 || nameAt >= data.cbData || folderAt >= data.cbData) continue;
                string name = Marshal.PtrToStringUni(data.lpData + nameAt) ?? "", folder = Marshal.PtrToStringUni(data.lpData + folderAt) ?? "";
                if (name.Length == 0) continue;
                list.Add((folder.Length > 0 ? System.IO.Path.Combine(folder, name) : name, (flags & 1) != 0));
            }
            _answer = list;
            Arrived.Set();
            return true;
        }
        catch (Exception ex) { Log.Write("Everything, ответ: " + ex.Message); return true; }
    }
}
