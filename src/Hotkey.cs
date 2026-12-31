using System;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Graphics.Imaging;
using static SpaceDesk.Native;

namespace SpaceDesk;

/// <summary>
/// Глобальные клавиши: Alt + Пробел — быстрый поиск, одиночное нажатие Win — «Пуск» оболочки.
/// Перехват клавиатуры живёт в отдельном потоке: если поток интерфейса занят, Windows не отключает перехват.
/// </summary>
internal static class Hotkey
{
    private const uint VK_SPACE = 0x20;
    private static SubclassProc? _proc; // держим ссылки, чтобы делегаты не собрал сборщик мусора
    private static HookProc? _hookProc;
    private static IntPtr _hook;
    private static IntPtr _hwnd;
    private static bool _swallowUp, _registered, _winDown, _winAlone;
    private static byte _winKey = 0x5B;
    private static long _lastKey;

    /// <summary>Когда последний раз нажимали или отпускали настоящую клавишу (Environment.TickCount64).</summary>
    public static long LastKeyTick => _lastKey;
    private static uint _hookThread;
    private static Microsoft.UI.Dispatching.DispatcherQueue? _queue;
    /// <summary>Чем вызывается поиск; собирается при каждом чтении, чтобы язык был текущим.</summary>
    public static string Description => _registered ? Text
            : _hook != IntPtr.Zero ? Text + " " + L.T("(сочетание занято другой программой, оболочка перехватывает его первой)")
            : L.T("клавишу назначить не удалось");

    // ---------- своё сочетание для поиска ----------

    private static uint _mods = MOD_ALT, _vk = VK_SPACE;
    private static volatile Action<string?>? _capture;
    /// <summary>Открыта история буфера по Win + V: цифры, Enter и Esc идут ей.</summary>
    public static volatile bool ClipKeys;
    private static uint _captureUp;

    private static readonly (uint vk, string name)[] KeyNames =
    {
        (0x20, "Space"), (0x0D, "Enter"), (0x09, "Tab"), (0x08, "Backspace"), (0x2D, "Insert"), (0x2E, "Delete"), (0x24, "Home"), (0x23, "End"),
        (0x21, "PageUp"), (0x22, "PageDown"), (0x25, "Left"), (0x26, "Up"), (0x27, "Right"), (0x28, "Down"), (0xC0, "`"), (0xBD, "-"), (0xBB, "="),
        (0xDB, "["), (0xDD, "]"), (0xDC, "\\"), (0xBA, ";"), (0xDE, "'"), (0xBC, ","), (0xBE, "."), (0xBF, "/"),
    };

    private static string KeyName(uint vk)
    {
        if ((vk >= 0x30 && vk <= 0x39) || (vk >= 0x41 && vk <= 0x5A)) return ((char)vk).ToString();
        if (vk >= 0x70 && vk <= 0x87) return "F" + (vk - 0x6F);
        foreach (var (code, name) in KeyNames) if (code == vk) return name;
        return "Key" + vk;
    }

    private static uint KeyCode(string name)
    {
        if (name.Length == 1 && char.IsAsciiLetterOrDigit(name[0])) return char.ToUpperInvariant(name[0]);
        if (name.Length > 1 && name[0] == 'F' && uint.TryParse(name.AsSpan(1), out uint f) && f is >= 1 and <= 24) return 0x6F + f;
        foreach (var (code, text) in KeyNames) if (text.Equals(name, StringComparison.OrdinalIgnoreCase)) return code;
        return name.StartsWith("Key") && uint.TryParse(name.AsSpan(3), out uint raw) && raw is > 0 and < 256 ? raw : 0;
    }

    private static string Compose(uint mods, uint vk) =>
        ((mods & 2) != 0 ? "Ctrl+" : "") + ((mods & 1) != 0 ? "Alt+" : "") + ((mods & 4) != 0 ? "Shift+" : "") + ((mods & 8) != 0 ? "Win+" : "") + KeyName(vk);

    private static bool Parse(string text, out uint mods, out uint vk)
    {
        mods = 0; vk = 0;
        string[] parts = text.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (text.TrimEnd().EndsWith("+")) parts = parts.Append("=").ToArray(); // сама клавиша «+»
        for (int i = 0; i < parts.Length; i++)
        {
            string p = parts[i];
            if (i < parts.Length - 1 && p.Equals("Ctrl", StringComparison.OrdinalIgnoreCase)) mods |= 2;
            else if (i < parts.Length - 1 && p.Equals("Alt", StringComparison.OrdinalIgnoreCase)) mods |= 1;
            else if (i < parts.Length - 1 && p.Equals("Shift", StringComparison.OrdinalIgnoreCase)) mods |= 4;
            else if (i < parts.Length - 1 && p.Equals("Win", StringComparison.OrdinalIgnoreCase)) mods |= 8;
            else if (i == parts.Length - 1) vk = KeyCode(p);
            else return false;
        }
        return vk != 0 && (mods != 0 || (vk >= 0x70 && vk <= 0x87));
    }

    /// <summary>Сочетание для поиска, как его показать человеку.</summary>
    public static string Text => string.Join(" + ", Compose(_mods, _vk).Split('+').Select(p => p == "Space" ? L.T("Пробел") : p.Length == 0 ? "+" : p));

    public static bool IsDefault => _mods == MOD_ALT && _vk == VK_SPACE;

    /// <summary>Читает сочетание из настроек; непонятное заменяется на Alt + Пробел.</summary>
    public static void Load()
    {
        if (!Parse(App.Settings.SpotKey, out _mods, out _vk)) { _mods = MOD_ALT; _vk = VK_SPACE; }
    }

    /// <summary>Назначает новое сочетание и сразу занимает его.</summary>
    public static void Assign(string keys)
    {
        if (!Parse(keys, out uint mods, out uint vk)) return;
        if (_registered) { UnregisterHotKey(_hwnd, 1); _registered = false; }
        _mods = mods; _vk = vk;
        App.Settings.SpotKey = Compose(mods, vk);
        App.Settings.Save();
        if (_hwnd != IntPtr.Zero && !RemoteDesk.Active) _registered = RegisterHotKey(_hwnd, 1, _mods | MOD_NOREPEAT, _vk);
        Log.Write($"Клавиши: поиск теперь по {App.Settings.SpotKey}; обычным способом: {_registered}");
    }

    /// <summary>Следующее нажатое сочетание не выполняется, а отдаётся сюда (null — отмена клавишей Esc).</summary>
    public static void Capture(Action<string?>? done) => _capture = done;

    private static uint ModsNow(KBDLLHOOKSTRUCT info) =>
        (((info.flags & 0x20) != 0 || Down(0x12)) ? 1u : 0) | (Down(0x11) ? 2u : 0) | (Down(0x10) ? 4u : 0) | ((Down(0x5B) || Down(0x5C) || _winDown) ? 8u : 0);

    private static bool IsModifier(uint vk) => vk is 0x10 or 0x11 or 0x12 or 0x5B or 0x5C or (>= 0xA0 and <= 0xA5);
    public static event Action? Pressed;
    public static event Action? WinPressed;
    public static event Action<int>? SwitchStep;
    public static event Action<int>? LockKey;
    public static event Action? SwitchCommit, SwitchCancel;
    private static bool _switching;

    /// <summary>Если сочетание Alt+Пробел освободилось (другая программа закрыта), занимаем его обычным способом.</summary>
    public static void TryRegister()
    {
        if (_registered || _hwnd == IntPtr.Zero || RemoteDesk.Active) return;
        if (!RegisterHotKey(_hwnd, 1, _mods | MOD_NOREPEAT, _vk)) return;
        _registered = true;
        Log.Write("Клавиши: Alt+Пробел теперь зарегистрирован обычным способом");
    }

    public static void Register(IntPtr hwnd)
    {
        _hwnd = hwnd;
        _queue = Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread();
        _proc = WndProc;
        SetWindowSubclass(hwnd, _proc, new UIntPtr(1), UIntPtr.Zero);
        EverythingClient.Attach(hwnd);
        Touchpad.Register(hwnd);
        Load();
        _registered = RegisterHotKey(hwnd, 1, _mods | MOD_NOREPEAT, _vk);
        int error = _registered ? 0 : Marshal.GetLastWin32Error();

        var ready = new System.Threading.ManualResetEventSlim();
        var thread = new System.Threading.Thread(() =>
        {
            _hookThread = GetCurrentThreadId();
            _hookProc = HookCallback;
            _hook = SetWindowsHookEx(13 /* WH_KEYBOARD_LL */, _hookProc, GetModuleHandle(null), 0);
            ready.Set();
            // Раз в несколько секунд перехват ставится заново. Так он остаётся первым в очереди (иначе другая программа,
            // например PowerToys, получает клавиши раньше и забирает Alt+Пробел) и восстанавливается, если Windows его сняла.
            SetTimer(IntPtr.Zero, UIntPtr.Zero, 4000, IntPtr.Zero);
            while (GetMessage(out MSG msg, IntPtr.Zero, 0, 0) > 0)
            {
                if (msg.message == 0x0113 /* WM_TIMER */ && msg.hwnd == IntPtr.Zero)
                {
                    long idle = Environment.TickCount64 - _lastKey;
                    if (!_winDown && !_swallowUp && !_switching && idle > 400)
                    {
                        IntPtr fresh = SetWindowsHookEx(13, _hookProc, GetModuleHandle(null), 0);
                        if (fresh != IntPtr.Zero) { IntPtr old = _hook; _hook = fresh; if (old != IntPtr.Zero) UnhookWindowsHookEx(old); }
                    }
                    continue;
                }
                TranslateMessage(ref msg);
                DispatchMessage(ref msg);
            }
            if (_hook != IntPtr.Zero) { UnhookWindowsHookEx(_hook); _hook = IntPtr.Zero; }
            if (_mouseHook != IntPtr.Zero) { UnhookWindowsHookEx(_mouseHook); _mouseHook = IntPtr.Zero; }
        }) { IsBackground = true, Name = "Space.desk keys", Priority = System.Threading.ThreadPriority.AboveNormal };
        thread.Start();
        ready.Wait(2000);

        Log.Write($"Клавиши: поиск по {App.Settings.SpotKey}, зарегистрирован: {_registered} (код {error}); перехват в отдельном потоке: {(_hook != IntPtr.Zero ? "включён" : "ошибка")}");
    }

    // Пробел над раскрытым центральным полем — пауза и продолжение.
    public static event Action? MediaKey;
    private static volatile bool _mediaHover;
    private static long _mediaSince, _lastOther;
    private static bool _spaceHeld;

    /// <summary>Курсор над раскрытым полем, и есть что ставить на паузу.</summary>
    public static void HoldSpace(bool on)
    {
        if (on && !_mediaHover) _mediaSince = Environment.TickCount64;
        _mediaHover = on;
    }

    private static bool _yielded;

    /// <summary>
    /// Пока работают в окне удалённого стола, Alt+Пробел отдаём ему: зарегистрированное сочетание Windows забрала бы себе.
    /// Вызывается часто из потока интерфейса.
    /// </summary>
    public static void SyncRemote()
    {
        bool remote = RemoteDesk.Active;
        if (remote && _registered)
        {
            UnregisterHotKey(_hwnd, 1);
            _registered = false;
            _yielded = true;
            Log.Write("Клавиши: отданы удалённому столу (" + RemoteDesk.Name + ")");
        }
        else if (!remote && _yielded)
        {
            _yielded = false;
            _registered = RegisterHotKey(_hwnd, 1, _mods | MOD_NOREPEAT, _vk);
            Log.Write("Клавиши: возвращены оболочке");
        }
    }

    public static void Unregister()
    {
        if (_hwnd != IntPtr.Zero) UnregisterHotKey(_hwnd, 1);
        if (_hookThread != 0) PostThreadMessage(_hookThread, 0x0012 /* WM_QUIT */, IntPtr.Zero, IntPtr.Zero);
    }

    private static IntPtr WndProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam, UIntPtr id, UIntPtr data)
    {
        if (msg == 0x004A /* WM_COPYDATA */ && lParam != IntPtr.Zero && EverythingClient.OnCopyData(lParam)) return new IntPtr(1);
        if (msg == 0x00FF /* WM_INPUT */) Touchpad.OnInput(lParam);
        if (msg == WM_HOTKEY && wParam.ToInt64() == 1)
        {
            try { Pressed?.Invoke(); } catch (Exception ex) { Log.Write("Быстрый поиск: " + ex.Message); }
            return IntPtr.Zero;
        }
        return DefSubclassProc(hwnd, msg, wParam, lParam);
    }

    private static bool Down(int key) => (GetAsyncKeyState(key) & 0x8000) != 0;

    private static void Raise(Action? handler, string what) => _queue?.TryEnqueue(() =>
    {
        try { handler?.Invoke(); } catch (Exception ex) { Log.Write(what + ": " + ex); }
    });

    // ---------- жест тачпада на рабочем столе ----------

    private static HookProc? _mouseProc;
    private static IntPtr _mouseHook;
    private static int _swipe;
    private static long _swipeTick, _swipeFired;
    private static bool _wheelSeen;
    private static long _swipeNoted;
    /// <summary>Двумя пальцами вверх по рабочему столу (вызывается не из потока интерфейса).</summary>
    public static event Action? DesktopSwipeUp;

    [DllImport("user32.dll")] private static extern IntPtr WindowFromPoint(POINT point);
    [DllImport("user32.dll")] private static extern IntPtr GetAncestor(IntPtr hwnd, uint flags);

    private static IntPtr MouseCallback(int code, IntPtr wParam, IntPtr lParam)
    {
        // Только прокрутка; всё остальное проходит мимо без задержки.
        if (code >= 0 && wParam.ToInt64() == 0x020A)
        {
            int delta = (short)(Marshal.ReadInt32(lParam, 8) >> 16);
            if (!_wheelSeen) { _wheelSeen = true; int first = delta; System.Threading.Tasks.Task.Run(() => Log.Write($"Жест: перехват видит прокрутку, первый шаг {first}")); }
            {
                long now = Environment.TickCount64;
                if (now - _swipeTick > 300) _swipe = 0;
                _swipeTick = now;
                _swipe += delta;
                if (_swipe <= -240)
                {
                    _swipe = 0;
                    if (now - _swipeFired > 900)
                    {
                        var point = new POINT { X = Marshal.ReadInt32(lParam, 0), Y = Marshal.ReadInt32(lParam, 4) };
                        IntPtr root = GetAncestor(WindowFromPoint(point), 2 /* GA_ROOT */);
                        var name = new System.Text.StringBuilder(64);
                        GetClassName(root, name, name.Capacity);
                        string cls = name.ToString();
                        bool desktop = cls == "Progman" || cls == "WorkerW";
                        bool note = desktop || now - _swipeNoted > 20000;
                        if (note) _swipeNoted = now;
                        if (note) System.Threading.Tasks.Task.Run(() => Log.Write($"Жест: прокрутка вниз над окном «{cls}», шаг {delta} — {(desktop ? "открываю все программы" : "не рабочий стол")}"));
                        if (desktop) { _swipeFired = now; DesktopSwipeUp?.Invoke(); }
                    }
                }
            }
        }
        return CallNextHookEx(_mouseHook, code, wParam, lParam);
    }

    private static IntPtr HookCallback(int code, IntPtr wParam, IntPtr lParam)
    {
        bool remote = code >= 0 && RemoteDesk.Active;
        if (remote)
        {
            // Активно окно удалённого стола: сначала предлагаем клавишу ему. Забрал — оболочка её не трогает.
            // Не забрал (например, RDP в окне настроен не перехватывать Win) — работаем как обычно, иначе открылся бы «Пуск» Windows.
            IntPtr taken = CallNextHookEx(_hook, code, wParam, lParam);
            if (taken != IntPtr.Zero)
            {
                _winDown = false; _swallowUp = false;
                if (_switching) { _switching = false; Raise(SwitchCancel, "Alt+Tab"); }
                _lastKey = Environment.TickCount64;
                return taken;
            }
        }
        if (code >= 0)
        {
            var info = Marshal.PtrToStructure<KBDLLHOOKSTRUCT>(lParam);
            long message = wParam.ToInt64();
            bool down = message == 0x100 || message == 0x104, up = message == 0x101 || message == 0x105;
            bool injected = (info.flags & 0x10) != 0;
            long now = Environment.TickCount64;
            if (!injected)
            {
                // Отпускание клавиши могло пройти мимо (блокировка экрана, окно с повышенными правами): тогда состояние
                // «клавиша нажата» зависло бы навсегда. При удержании повторы идут чаще, так что долгая пауза — это новое нажатие.
                if (now - _lastKey > 1500)
                {
                    _winDown = false; _swallowUp = false; _spaceHeld = false;
                    if (_switching) { _switching = false; Raise(SwitchCancel, "Alt+Tab"); }
                }
                _lastKey = now;
            }

            // Буфер открыт клавишами: цифра вставляет запись с этим номером, Enter — первую, Esc закрывает.
            if (ClipKeys && !injected && down && !_winDown && ModsNow(info) == 0 && (info.vkCode == 0x1B || info.vkCode == 0x0D || (info.vkCode >= 0x31 && info.vkCode <= 0x39)))
            {
                int pick = info.vkCode == 0x1B ? -1 : info.vkCode == 0x0D ? 0 : (int)info.vkCode - 0x31;
                _captureUp = info.vkCode;
                _queue?.TryEnqueue(() => App.TopBar?.PickClip(pick));
                return new IntPtr(1);
            }

            // Человек назначает своё сочетание: первое нажатие с модификатором (или F-клавиша) забираем и отдаём настройкам.
            if (!injected && up && _captureUp != 0 && info.vkCode == _captureUp) { _captureUp = 0; return new IntPtr(1); }
            if (!injected && down && _capture is { } capture && !IsModifier(info.vkCode))
            {
                uint held = ModsNow(info);
                string? keys = info.vkCode == 0x1B && held == 0 ? null : Compose(held, info.vkCode);
                if (keys == null || held != 0 || (info.vkCode >= 0x70 && info.vkCode <= 0x87))
                {
                    _capture = null;
                    _captureUp = info.vkCode;
                    _winAlone = false;
                    if ((held & 1) != 0) { keybd_event(0xFF, 0, 0, UIntPtr.Zero); keybd_event(0xFF, 0, 2, UIntPtr.Zero); }
                    _queue?.TryEnqueue(() => { try { capture(keys); } catch { } });
                    return new IntPtr(1);
                }
            }

            // Caps / Num / Scroll Lock: сообщаем, чтобы показать островок с новым состоянием (к отпусканию клавиши оно уже сменилось).
            if (!injected && up && (info.vkCode == 0x14 || info.vkCode == 0x90 || info.vkCode == 0x91))
            {
                int key = (int)info.vkCode;
                _queue?.TryEnqueue(() => { try { LockKey?.Invoke(key); } catch { } });
            }

            // Если после раскрытия поля печатали что-то ещё, пробел остаётся тексту: курсор мог просто лежать сверху экрана.
            if (!injected && info.vkCode != VK_SPACE && down) _lastOther = now;
            if (!injected && info.vkCode == VK_SPACE)
            {
                if (up && _spaceHeld) { _spaceHeld = false; return new IntPtr(1); }
                if (down && _spaceHeld) return new IntPtr(1);
                bool plain = (info.flags & 0x20) == 0 && !Down(0x10) && !Down(0x11) && !Down(0x5B) && !Down(0x5C) && !_winDown;
                if (down && plain && _mediaHover && _lastOther < _mediaSince)
                {
                    _spaceHeld = true;
                    Raise(MediaKey, "Пробел в плеере");
                    return new IntPtr(1);
                }
            }

            // Alt+Tab: свой переключатель окон. Пока удерживается Alt, Tab и стрелки выбирают окно, отпускание Alt открывает его.
            if (!injected && App.Settings.OwnAltTab)
            {
                bool altHeld = (info.flags & 0x20) != 0;
                if (info.vkCode == 0x09 && altHeld && !Down(0x11) && !Down(0x5B) && !Down(0x5C))
                {
                    if (down)
                    {
                        if (!_switching)
                        {
                            _switching = true;
                            keybd_event(0xFF, 0, 0, UIntPtr.Zero); // чтобы отпускание Alt не открыло меню программы
                            keybd_event(0xFF, 0, 2, UIntPtr.Zero);
                        }
                        int step = Down(0x10) ? -1 : 1;
                        _queue?.TryEnqueue(() => { try { SwitchStep?.Invoke(step); } catch (Exception ex) { Log.Write("Alt+Tab: " + ex.Message); } });
                    }
                    return new IntPtr(1);
                }
                if (_switching)
                {
                    if ((info.vkCode == 0x12 || info.vkCode == 0xA4 || info.vkCode == 0xA5) && up) { _switching = false; Raise(SwitchCommit, "Alt+Tab"); }
                    else if (info.vkCode == 0x1B) { if (down) { _switching = false; Raise(SwitchCancel, "Alt+Tab"); } return new IntPtr(1); }
                    else if (info.vkCode == 0x25 || info.vkCode == 0x27 || info.vkCode == 0x26 || info.vkCode == 0x28)
                    {
                        int step = info.vkCode == 0x25 || info.vkCode == 0x26 ? -1 : 1;
                        if (down) _queue?.TryEnqueue(() => { try { SwitchStep?.Invoke(step); } catch { } });
                        return new IntPtr(1);
                    }
                }
            }

            // Одиночное нажатие Win открывает «Пуск» оболочки. Само нажатие Win до Windows не доходит;
            // если следом нажата другая клавиша, оболочка сама отправляет Win и эту клавишу — сочетания работают как обычно.
            if (!injected && App.Settings.WinKeyStart)
            {
                bool win = info.vkCode == 0x5B || info.vkCode == 0x5C;
                if (win && down)
                {
                    if (!_winDown) { _winDown = true; _winAlone = true; _winKey = (byte)info.vkCode; }
                    if (_winAlone) return new IntPtr(1);
                }
                else if (win && up && _winDown)
                {
                    _winDown = false;
                    if (_winAlone) { System.Threading.Tasks.Task.Run(() => Log.Write("Клавиши: Win пойман перехватом" + (remote ? "; удалённый стол (" + RemoteDesk.Name + ") её не забрал" : ""))); Raise(WinPressed, "Клавиша Win"); return new IntPtr(1); }
                }
                else if (!win && down && _winDown && _winAlone && info.vkCode == 0x56 && App.Settings.WinVClip && !remote)
                {
                    // Win + V: история буфера обмена самой оболочки, в центральном поле.
                    _winAlone = false;
                    _captureUp = 0x56;
                    _queue?.TryEnqueue(() => App.TopBar?.OpenClipKeys());
                    return new IntPtr(1);
                }
                else if (!win && down && _winDown && _winAlone)
                {
                    _winAlone = false;
                    uint extended = (info.flags & 0x01) != 0 ? 1u : 0u;
                    keybd_event(_winKey, 0, 1, UIntPtr.Zero);
                    keybd_event((byte)info.vkCode, (byte)info.scanCode, extended, UIntPtr.Zero);
                    return new IntPtr(1);
                }
            }

            if (info.vkCode == _vk && !_registered && !remote && !injected)
            {
                if (down && ModsNow(info) == _mods)
                {
                    if (!_swallowUp)
                    {
                        _swallowUp = true;
                        // Пустое нажатие, чтобы отпускание Alt не открыло меню активной программы.
                        if ((_mods & 1) != 0) { keybd_event(0xFF, 0, 0, UIntPtr.Zero); keybd_event(0xFF, 0, 2, UIntPtr.Zero); }
                        _winAlone = false;
                        System.Threading.Tasks.Task.Run(() => Log.Write("Клавиши: сочетание поиска поймано перехватом"));
                        Raise(Pressed, "Быстрый поиск");
                    }
                    return new IntPtr(1);
                }
                if (up && _swallowUp) { _swallowUp = false; return new IntPtr(1); }
            }
        }
        return remote ? IntPtr.Zero : CallNextHookEx(_hook, code, wParam, lParam); // удалённому столу уже предложено выше
    }
}

/// <summary>Активно ли сейчас окно удалённого стола или виртуальной машины.</summary>
internal static class RemoteDesk
{
    // Начала имён программ: у некоторых в имени есть версия или номер (AnyDesk-1a2b3c.exe).
    private static readonly string[] Clients =
    {
        "mstsc", "msrdc", "rdcman", "mremoteng", "remotedesktopmanager", "anydesk", "rustdesk", "teamviewer", "parsecd",
        "vmconnect", "vmware", "vmplayer", "virtualboxvm", "vncviewer", "tvnviewer", "remote-viewer", "wfica32", "cdviewer",
        "nxplayer", "moonlight", "strwinclt", "screenconnect", "horizon-client",
    };

    [DllImport("kernel32.dll")] private static extern IntPtr OpenProcess(uint access, bool inherit, uint pid);
    [DllImport("kernel32.dll")] private static extern bool CloseHandle(IntPtr handle);
    [DllImport("kernel32.dll", EntryPoint = "QueryFullProcessImageNameW", CharSet = CharSet.Unicode)]
    private static extern bool ProcessPath(IntPtr process, uint flags, System.Text.StringBuilder path, ref int size);

    private sealed record Seen(IntPtr Hwnd, uint Pid, bool Remote, string Name);
    private static volatile Seen _seen = new(IntPtr.Zero, 0, false, "");

    public static string Name => _seen.Name;

    /// <summary>Вызывается на каждое нажатие, поэтому программа определяется один раз на окно.</summary>
    public static bool Active
    {
        get
        {
            IntPtr hwnd = GetForegroundWindow();
            if (hwnd == IntPtr.Zero) return false;
            GetWindowThreadProcessId(hwnd, out uint pid);
            Seen seen = _seen;
            if (seen.Hwnd == hwnd && seen.Pid == pid) return seen.Remote;
            string name = NameOf(pid);
            seen = new Seen(hwnd, pid, Clients.Any(c => name.StartsWith(c, StringComparison.OrdinalIgnoreCase)), name);
            _seen = seen;
            return seen.Remote;
        }
    }

    private static string NameOf(uint pid)
    {
        IntPtr process = OpenProcess(0x1000 /* PROCESS_QUERY_LIMITED_INFORMATION */, false, pid);
        if (process == IntPtr.Zero) return "";
        try
        {
            var path = new System.Text.StringBuilder(1024);
            int size = path.Capacity;
            return ProcessPath(process, 0, path, ref size) ? Path.GetFileNameWithoutExtension(path.ToString()) : "";
        }
        finally { CloseHandle(process); }
    }
}

/// <summary>
/// Средства отладки, работают только при запуске из папки разработки:
/// команды из файла logs\cmd.txt и снимки собственного интерфейса оболочки (без чужих окон).
/// </summary>
internal static class DevTools
{
    private static DispatcherTimer? _timer;

    public static void Start()
    {
        if (!Log.DevMode) return;
        _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _timer.Tick += async (_, _) => await PollAsync();
        _timer.Start();
    }

    private static async Task PollAsync()
    {
        string file = Path.Combine(Log.Folder, "cmd.txt");
        if (!File.Exists(file)) return;
        string[] lines;
        try { lines = File.ReadAllLines(file); File.Delete(file); } catch { return; }
        foreach (string raw in lines)
        {
            string line = raw.Trim();
            if (line.Length == 0) continue;
            try { await RunAsync(line); }
            catch (Exception ex) { Log.Write("Отладка «" + line + "»: " + ex.Message); }
        }
    }

    private static async Task RunAsync(string line)
    {
        string[] parts = line.Split(' ', 2);
        string arg = parts.Length > 1 ? parts[1] : "";
        switch (parts[0])
        {
            case "open":
                App.TopBar?.DebugOpen(arg);
                await Task.Delay(700);
                break;
            case "type":
                App.DebugType(arg);
                await Task.Delay(900);
                break;
            case "sounds": // отладка: папка со звуками как свой набор
                Log.Write("Звуки из папки: " + (await Sounds.ImportAsync(arg) is { Length: > 0 } problem ? problem : "готово"));
                break;
            case "wait":
                await Task.Delay(int.TryParse(arg, out int ms) ? ms : 500);
                break;
            case "snap":
                await SnapAsync(arg.Length > 0 ? arg : "snap");
                break;
            case "shot":
                await ShotAsync(arg.Length > 0 ? arg : "shot");
                break;
            case "close":
                App.CloseAllPopups();
                break;
            case "icondump":
                _ = ShellIcons.DumpAsync();
                break;
            case "tileplan":
                Log.Write(Tiler.Plan());
                break;
            case "state":
                Log.Write(AiStatus.Diagnostics());
                Log.Write("Автозапуск: " + Autostart.Enabled + " [" + Autostart.RawValue + "]; недавних ярлыков: " + CountRecent());
                Log.Write(App.Dock?.DebugState() ?? "дока нет");
                Log.Write(Tiler.DebugState());
                Log.Write(TrayHost.DebugState());
                Log.Write("Обои: " + Wallpaper.Status);
                try
                {
                    Log.Write("Старая папка данных " + Settings.OldFolder + ": " + (Directory.Exists(Settings.OldFolder)
                        ? string.Join("; ", new DirectoryInfo(Settings.OldFolder).EnumerateFileSystemInfos().Select(f => f.Name + " " + f.LastWriteTime.ToString("dd.MM HH:mm")))
                        : "нет"));
                }
                catch (Exception ex) { Log.Write("Старая папка данных: " + ex.Message); }
                Log.Write("Состояние: приложений " + Apps.All.Count + ", имён в поиске " + FileIndex.Count + ", агентов ИИ " + AiStatus.Current.Count +
                          ", закреплено " + App.Settings.Pinned.Count + ", окон " + WindowTracker.Snapshot().Count + "; " + string.Join(", ", WindowTracker.Snapshot().Select(w => Path.GetFileName(w.ExePath)).Distinct().Take(12)));
                break;
        }
    }

    /// <summary>
    /// Снимок того, как окна оболочки выглядят на экране вместе со стеклом.
    /// Берутся только прямоугольники собственных окон оболочки.
    /// </summary>
    private static async Task ShotAsync(string name)
    {
        foreach (var (title, window) in App.AllWindows())
        {
            if (!window.Visible) continue;
            IntPtr hwnd = WinRT.Interop.WindowNative.GetWindowHandle(window);
            if (!GetWindowRect(hwnd, out RECT r) || r.Width <= 0 || r.Height <= 0) continue;
            int w = r.Width, h = r.Height;
            IntPtr screen = GetDC(IntPtr.Zero);
            IntPtr mem = CreateCompatibleDC(screen);
            IntPtr bmp = CreateCompatibleBitmap(screen, w, h);
            IntPtr old = SelectObject(mem, bmp);
            byte[] bits = new byte[w * h * 4];
            try
            {
                StretchBlt(mem, 0, 0, w, h, screen, r.Left, r.Top, w, h, 0x00CC0020);
                SelectObject(mem, old);
                var header = new BITMAPINFOHEADER { biSize = (uint)Marshal.SizeOf<BITMAPINFOHEADER>(), biWidth = w, biHeight = -h, biPlanes = 1, biBitCount = 32 };
                GetDIBits(screen, bmp, 0, (uint)h, bits, ref header, 0);
            }
            finally
            {
                DeleteObject(bmp);
                DeleteDC(mem);
                ReleaseDC(IntPtr.Zero, screen);
            }
            for (int i = 3; i < bits.Length; i += 4) bits[i] = 255;
            using var stream = new Windows.Storage.Streams.InMemoryRandomAccessStream();
            BitmapEncoder encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, stream);
            encoder.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Ignore, (uint)w, (uint)h, 96, 96, bits);
            await encoder.FlushAsync();
            var bytes = new byte[stream.Size];
            using (var reader = new Windows.Storage.Streams.DataReader(stream.GetInputStreamAt(0)))
            {
                await reader.LoadAsync((uint)stream.Size);
                reader.ReadBytes(bytes);
            }
            File.WriteAllBytes(Path.Combine(Log.Folder, name + "-" + title + ".png"), bytes);
        }
        Log.Write("Снимок экрана окон оболочки «" + name + "» сохранён");
    }

    private static int CountRecent()
    {
        try { return Directory.GetFiles(Environment.GetFolderPath(Environment.SpecialFolder.Recent), "*.lnk").Length; }
        catch { return -1; }
    }

    /// <summary>Сохраняет картинки всех видимых окон оболочки (только их собственное содержимое).</summary>
    private static async Task SnapAsync(string name)
    {
        foreach (var (title, window) in App.AllWindows())
        {
            if (window.Content is not FrameworkElement root || root.XamlRoot == null || !window.Visible) continue;
            if (root.ActualWidth < 1 || root.ActualHeight < 1) continue;
            var bitmap = new RenderTargetBitmap();
            await bitmap.RenderAsync(root);
            var pixels = await bitmap.GetPixelsAsync();
            string path = Path.Combine(Log.Folder, name + "-" + title + ".png");
            using var stream = new Windows.Storage.Streams.InMemoryRandomAccessStream();
            BitmapEncoder encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, stream);
            encoder.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied, (uint)bitmap.PixelWidth, (uint)bitmap.PixelHeight, 96, 96,
                System.Runtime.InteropServices.WindowsRuntime.WindowsRuntimeBufferExtensions.ToArray(pixels));
            await encoder.FlushAsync();
            var bytes = new byte[stream.Size];
            using (var reader = new Windows.Storage.Streams.DataReader(stream.GetInputStreamAt(0)))
            {
                await reader.LoadAsync((uint)stream.Size);
                reader.ReadBytes(bytes);
            }
            File.WriteAllBytes(path, bytes);
        }
        Log.Write("Снимок «" + name + "» сохранён");
    }
}
