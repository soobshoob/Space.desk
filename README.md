<img src="brand/space-desk.png" width="96" alt="Space.desk icon">

# Space.desk

English | [Українська](README.uk.md)

A desktop shell for Windows 10/11 in a "liquid glass" style: a top bar, a dock, a search window, a full-screen app grid and small panels that take the place of the taskbar. Windows itself stays as it is underneath.

![Space.desk: top bar, dock, settings and search](docs/preview.png)

I believe software is becoming personal: you say what you need, and AI makes it. This program is made that way: AI does the development. I publish it to share it. It costs nothing and carries no ads. You may use it and change it freely; you may not sell it or pass it off as your own.

Space.desk does not replace Explorer and does not patch the system. It hides the Windows taskbar while it runs and brings it back when you quit.

## Install

You can install it yourself for free with the steps below. Only the author may offer paid installation or setup.

**With the installer**

1. Download `Space.desk-Setup.exe` from [Releases](https://github.com/soobshoob/Space.desk/releases).
2. Run it. It needs no administrator rights, installs for the current user into `%LocalAppData%\Programs\Space.desk`, adds a Start menu shortcut and starts the shell with Windows.
3. The file is not signed, so Windows may warn about an unknown publisher: **More info → Run anyway**.

**Without the installer**

1. Download `Space.desk-<version>-portable.zip` from the same page and unpack all of it into one folder.
2. Run `Space.desk.exe`.

**Remove:** Windows Settings → Apps → Installed apps → Space.desk. Settings and notes stay in `%LocalAppData%\Space.desk`; delete that folder by hand if you do not need them.

**If the taskbar does not come back** after a crash, run `Space.desk.exe --restore`.

## Set up

Click your picture at the left end of the top bar and choose the shell settings.

| Tab | What to set there |
| --- | --- |
| Look | Transparency, text and icon size, light or dark theme, the program icon in colour or black and white, wallpapers for day and night |
| Sounds | Ten sound sets for notifications and the whole system, your own folder or a file for each event |
| Bar | What the bar shows, clock format, city for the weather |
| Windows | When the dock hides, on which monitors it is shown, window tiling and the gap |
| Screensaver | Picture folder, delay, motion, lock afterwards |
| System | File manager, language (Ukrainian or English), the Win key, notifications, start with Windows |
| Help | All commands and gestures; about the program and the license |

Two things live outside the shell:

- **File search** uses [Everything](https://www.voidtools.com/) when it is running. Without it the shell uses its own, simpler list.
- **Notifications** must be turned on in Windows (Settings → System → Notifications). The shell then shows them as its own cards and moves the Windows banners out of the way.

## What is inside

**Top bar.** Active app, quick buttons, tray icons, keyboard layout, Wi-Fi, Bluetooth, volume, brightness, notifications, calendar, "keep awake". The field in the middle opens on hover: system load, network with VPN switches, a week of weather for your cities, or a music player. The menu on the right connects Wi-Fi networks and Bluetooth devices and sets sleep time and the lid action. All of it is also available from search: `w berlin`, `wifi`, `bt`, `caf 45`, `sleep 30`, `lid`, `vol 40`.

**Dock.** Start, all apps, pinned and running programs, Downloads, Recycle Bin. Window previews on hover, force-quit from the menu.

**Search: Alt + Space.** Programs, files (`f name`), files by extension (`.pdf`), a calculator, web and AI (`g`, `yt`, `ai`, `gpt`), shell commands.

**Commands from the search.** Type `>` and any PowerShell or CMD command. A command that only does something (`reboot`, `mkdir`) runs without a window; a command that shows something (`tree`, `ipconfig`) opens in Windows Terminal with PowerShell 7 if it is installed. `sudo` in front runs it as administrator. Well-known commands work without the `>`. Note that `reboot`, `shutdown`, `logoff` and `sleep` act as soon as you press Enter.

**Windows.** Tiling with several layouts; 3D programs keep the full width of the screen. Own Alt + Tab with live previews.

**Desktop.** Sticky notes, wallpapers by time of day, a photo screensaver.

**Touchpad.** Two fingers up on the desktop opens all programs, two fingers down closes them.

## The centre of the bar: clipboard and shelf

The centre field of the bar is a black notch hanging from the top edge of the screen; on hover it grows into a panel with pages: system, network, weather, music, clipboard and shelf. Settings → Bar → "Centre field" switches it back to a pill in the colour of the bar.

- **Clipboard** keeps the last 30 things you copied (text, files, pictures). Click one to paste it into the window you were working in. The history lives in memory only: nothing is written to disk, it is empty after a restart, and entries that programs mark as not for history (password managers do) are skipped.
- **Shelf** holds files and folders you drop on the centre of the bar. They stay where they are; the shelf only remembers the paths. Drag them from the shelf into any program, one by one or all at once.

Opening the field always starts at **Home**: a grid of tiles (music, calendar, weather, system, network, clipboard, shelf, notifications, an app to launch) that you arrange yourself with the pencil button — pick the tiles, their sizes and the number of rows. Tabs at the top lead to notifications, the clipboard and the shelf. The field is alive: while music plays it shows the title and a wave; a notification, a copy or a newly connected Bluetooth device makes it grow to fit and then shrink back. With the notch look, Windows notifications appear in the field and stay on the Notifications tab; with the pill look they stay as cards on the right.

**Song lyrics.** What is playing is read from Windows, so no Spotify sign-in is needed. The lyrics themselves come from the open lrclib.net database: the title and the artist of the song are sent there and nothing else. Settings → Bar → "Song lyrics" turns it off. "More colour" in the same place adds colour accents.

**Weather** comes from the open Open-Meteo service. If Windows cannot find the address of that server (a DNS fault at the router, the provider or a VPN), the program asks the public resolver 1.1.1.1 for it, as browsers do: only the name of the weather server goes there. Without a connection the last forecast is shown with its time.

## Updates

Once a day the program asks GitHub for the number of the latest version (a small file of the latest release on `github.com`, and `api.github.com` if that does not answer; both are public pages of this repository). It sends nothing about you or your files; GitHub sees your IP address, as any website does. When a new version is out, a notice appears at the top: **Update** downloads the installer into `%LOCALAPPDATA%\Space.desk-update`, checks its size and SHA-256 against what GitHub publishes, puts the Windows taskbar back, installs the version over the old one and opens the shell again. Settings, notes and the start-with-Windows choice stay as they were, and the installer is deleted afterwards. **Later** or a swipe hides the notice for a day; it never shows over full-screen programs.

To turn the check off: Settings → System → "Tell me about updates". To check by hand: Settings → Help → "Check for updates", or type `update` in search. Only the installed copy updates itself; the portable copy opens the release page.

## Build from source

You need Windows 10 19041 or newer, x64, and the [.NET SDK 10](https://dotnet.microsoft.com/download).

```
build.cmd              build into dist\
run.cmd                start the shell
update-installed.cmd   rebuild and update an installed copy
```

For the installer, create an empty file `make-setup.flag` next to `build.cmd` and build again; the result is `release\Space.desk-Setup.exe`. On GitHub: Actions → Release → Run workflow.

`src/` is the shell (C#, WinUI 3), `setup/` is the installer, `brand/` holds the icons.

## License

Source available: the code is open to read and change, selling is not allowed. Free for any use, including at work.

- [LICENSE.md](LICENSE.md) (English, the main text)
- [LICENSE.uk.md](LICENSE.uk.md) (Ukrainian)
- [THIRD-PARTY-LICENSES.txt](THIRD-PARTY-LICENSES.txt): parts made by other people, under their own licenses

The tray icon host is adapted from [ManagedShell](https://github.com/cairoshell/ManagedShell) (Apache 2.0) and the transparent window from [WinUIEx](https://github.com/dotMorten/WinUIEx) (MIT). City names near you come from [GeoNames](https://www.geonames.org/) (CC BY 4.0) and are looked up offline. The sound sets "Ubuntu" ([Yaru](https://github.com/ubuntu/yaru), Mads Rosendahl) and "[KDE Ocean](https://invent.kde.org/plasma/ocean-sound-theme)" (Guilherme Marçal Silva) are CC BY-SA 4.0. Weather comes from [Open-Meteo](https://open-meteo.com/); its free service is meant for non-commercial use.

## The Space family / Родина Space

- [Space.explore](https://github.com/soobshoob/Space.explore): file manager
- [Space.pdf](https://github.com/soobshoob/Space.pdf): PDF
- [Space.tools (Backpack)](https://github.com/soobshoob/backpack): a set of tools

This is a personal project in active development. Expect rough edges.
