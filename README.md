# Space.desk

A desktop shell for Windows 10/11 in a "liquid glass" style: a top bar, a dock, a Spotlight-style search, a full-screen app grid and a set of small panels that replace the taskbar — while Windows itself stays untouched underneath.

![Space.desk: top bar, dock, settings and search](docs/preview.png)

Space.desk does not replace Explorer and does not patch the system. It hides the Windows taskbar while it runs and brings it back when you quit.

## Install

1. Download `Space.desk-Setup.exe` from the [Releases](https://github.com/soobshoob/Space.desk/releases) page.
2. Run it. It installs for the current user only (no administrator rights) into `%LocalAppData%\Programs\Space.desk`, adds a Start menu shortcut and starts the shell with Windows.
3. To remove it: Windows Settings → Apps → Installed apps → Space.desk.

The installer is not code-signed, so Windows SmartScreen may ask for confirmation on first run.

If the shell ever closes abnormally and the taskbar does not come back, run `Space.desk.exe --restore`.

## What is inside

**Top bar**
- Profile picture, the active app name and quick buttons: search, files, Windows settings, a new sticky note.
- A central "island" that expands on hover: system load, network, weather, music with live bars.
- Hidden tray icons in their own panel, keyboard layout, Wi-Fi / Bluetooth / volume / brightness panel, calendar, a "keep awake" switch.
- Own on-screen indicators for volume, brightness, mute, Caps Lock and Num Lock.

**Dock**
- Start, all apps, pinned and running apps, Downloads stack, Recycle Bin.
- Window previews on hover, force-quit from the context menu.
- One dock, a dock per monitor, or a dock that follows the cursor.

**Search (Alt + Space)**
- Apps, files (through [Everything](https://www.voidtools.com/) when it is running; type `f name` for files only), a calculator, web and AI prefixes (`g`, `yt`, `ai`, `gpt`), shell commands.
- Folders open in the file manager you choose: Explorer, OneCommander or Space.Explore.

**Windows**
- Automatic tiling with several layouts (columns, rows, master, spiral), an adjustable gap, drag a window onto another to swap them.
- Own Alt + Tab switcher with live previews.

**Desktop**
- Sticky notes: paper or glass style, size follows the text, bold / italic / underline / strikethrough, headings, timestamps, a place line, shortcuts to files.
- Two wallpapers that switch by time of day or by sunrise and sunset.
- A photo screensaver: folder of pictures, zoom or drift, transitions, optional lock.

**Touchpad**
- Two fingers up on the desktop opens the app grid, two fingers down closes it; pages follow your fingers.

The interface is available in Ukrainian and English.

## Build from source

Requirements: Windows 10 19041 or newer, x64, [.NET SDK 10](https://dotnet.microsoft.com/download).

```
build.cmd        build into dist\
run.cmd          start the shell with its watchdog
update-installed.cmd   rebuild and update an already installed copy
```

To build the installer, create an empty file `make-setup.flag` next to `build.cmd` and build again; the result is `release\Space.desk-Setup.exe`.

Project layout:

| Path | What |
| --- | --- |
| `src/` | The shell: C#, WinUI 3 (Windows App SDK), unpackaged and self-contained |
| `setup/` | The installer: a small .NET Framework 4.8 program with the app embedded as a zip |

Settings and notes are stored in `%LocalAppData%\Space.desk`.

## Notes

- The tray icon host follows the approach of [ManagedShell](https://github.com/cairoshell/ManagedShell) (Apache 2.0): a window that receives the notification-area messages and forwards them to the real taskbar.
- This is a personal project in active development. Expect rough edges.
