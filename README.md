<img src="assets/icon.png" width="96" alt="TabDash icon">

# TabDash

A status dashboard with big buttons for an old tablet used as a second monitor through [spacedesk](https://www.spacedesk.net/). One small exe, black and white, and it only repaints what changed, which suits a link that crawls along at 10 fps.

![TabDash with sample data](docs/screenshot.png)

*Screenshot uses sample data.*

## What you get

- Wi-Fi name and signal, speeds, ping, data used today, and a warning when a captive portal wants you to log in again
- CPU, memory, battery, disk space and the hungriest apps
- Claude plan usage (5 hour and weekly limits), off until you turn it on
- Latest Windows notifications on the dashboard, with a full ALERTS page (off until you turn it on)
- GitHub notifications and pull requests (add the `github` skin to your layout)
- Your Google Calendar: next events on the dashboard and a full month view, with deadlines mixed in
- Media keys, per-app volume, app launchers, mic mute, lock, sleep, a focus timer, a speed test and your own macros

- Screens off: blacks out every other screen and holds keyboard and mouse until you enter your PIN

Tabs slide, buttons sink when tapped and changed text fades in. Turn it off with **TOOLS > Animations** if your link struggles.

Tapping a button doesn't steal focus from whatever you're doing on the main screen.

## Install

1. Download `TabDash.exe` from [Releases](https://github.com/Starmarine06/TabDash/releases/latest) and put it wherever you like.
2. Connect your tablet with spacedesk, then run the exe. Without a spacedesk screen it opens as a normal window.
3. Open **SETTINGS** and switch on **Auto start**. From then on it opens when the tablet connects.

Windows 10 or 11. It uses the .NET Framework that's already part of Windows, so there's nothing else to install. The exe isn't code signed, so SmartScreen may warn you the first time.

Optional extras:

- GitHub panel: add the `github` skin to your layout, install the [GitHub CLI](https://cli.github.com/) and run `gh auth login`.
- Claude usage panel: sign in to Claude Code on the same PC, then switch it on in SETTINGS.

## Settings

Everything in the SETTINGS tab is saved the moment you tap it.

| Button | What it does |
|---|---|
| Auto start | Runs a small watcher at sign-in that opens the dashboard when the tablet connects |
| Screen | `auto` picks the smallest spacedesk screen, or pin one resolution |
| Auto close | Closes the dashboard when the tablet disconnects |
| Claude usage, GitHub | Turn those panels on or off |
| Show Wi-Fi | Hides the network name and local IP |
| Accent colour, Focus | Colour and focus timer length |

Files live in `%APPDATA%\TabDash`. The same tab opens your skins folder and layout, and can reset them.

## Calendar

1. In Google Calendar on the web, open the calendar's **Settings** and copy **Secret address in iCal format**.
2. On the dashboard, open **CALENDAR** and tap **Paste link**.

The current or next event gets a large card with a countdown, the rest are grouped by day, and each title keeps its own colour.

Repeat for more calendars, each link gets added to the rest. **Links** lists every calendar with its name, event count and any error, and a **Remove** button (tap twice) for each. **Remove all** forgets every link. If one link fails, the others keep working. Tap a day to see what's on it.

- Read only. You add and edit events in Google.
- It refreshes every 5 minutes, and Google can take longer than that to update the file.
- Anyone with the secret address can read that calendar. TabDash stores it encrypted for your Windows account. If it leaks, reset it in Google's settings.
- Clipboard history may keep a copy after you paste. Clear it if you share the PC.
- Some school and work accounts don't offer the secret address.
- Other calendars that publish an https `.ics` link work too.

## Notifications

Open **ALERTS** and tap **Show**. The dashboard lists the three newest toasts from the Windows notification centre, and the ALERTS page holds up to 60.

- Read only. Clearing a notification in Windows removes it here too.
- Message text is visible to anyone who can see the tablet.
- Nothing is saved or sent anywhere.
- If it asks for access, tap **Access settings** and let apps read your notifications.

## Screens off

Set a PIN under **SETTINGS > Set PIN**, then tap **SYSTEM > Screens off**. Every screen except the dashboard's goes black, a laptop panel drops to minimum brightness, and keyboard and mouse stop working outside the tablet. Type the PIN on the tablet or the keyboard, then OK.

With Oxide installed, **SETTINGS > Oxide** picks what happens to [Oxide](https://github.com/Starmarine06/oxide) when the screens go off: `notify` says on the tablet that it's still running, `close` quits it (needs Oxide 1.5.0 or newer), `off` does nothing.

## Updates

At startup the dashboard asks GitHub whether there's a newer release. If there is, it says so on the tablet and **SETTINGS** shows an **Update to** key. Tap it twice: the new `TabDash.exe` is downloaded, checked against the release's SHA-256, swapped in and started. Nothing is downloaded before that. **SETTINGS > Update check** turns it off.

- The screens are covered, not powered off. A laptop backlight may still glow faintly.
- This isn't a security lock. Ctrl+Alt+Del, signing out or restarting gets past it. Use Win+L when it matters.
- If the tablet disconnects while screens are off, Windows locks.
- Game controllers aren't blocked, and an exclusive fullscreen game may draw over the cover.
- Forgot the PIN? Restart, then delete `pinHash` and `pinSalt` from `settings.json`.

## Skins

Every panel is a skin: a `skin.json` listing its text, bars, graphs and lists, placed by `layout.json`. Move panels around, drop the ones you don't want, or build your own from a command, a web address or a text file. Changes load while it runs.

The full reference is in [docs/SKINS.md](docs/SKINS.md).

## Your own buttons

Tap **TOOLS > Edit buttons**, change `buttons.json`, then tap **Refresh all**. Each button takes one action:

```json
{"label": "Mute Discord", "icon": "E720", "keys": "ctrl+shift+m"}
{"label": "Say gg",       "icon": "E76E", "text": "gg"}
{"label": "Notes",        "icon": "E70F", "run": "notepad.exe"}
```

`icon` is a [Segoe MDL2 Assets](https://learn.microsoft.com/windows/apps/design/style/segoe-ui-symbol-font) code. Paths may use variables like `%USERPROFILE%`.

Deadlines go in `deadlines.txt`, one per line: `2027-01-15 | Submit the report`.

**Games:** keystroke and typing macros are blocked while a few anti-cheat games have focus. Media and system buttons that send keys aren't blocked. Use them in a match at your own risk.

## What it talks to

| Where | Why |
|---|---|
| `msftconnecttest.com` | Online or captive portal check, every 15 s |
| `1.1.1.1` | Ping, every 5 s |
| Your calendar links | Only once you add one, every 5 minutes |
| `api.github.com`, for the latest release | At startup, unless Update check is off. The exe is downloaded only when you tap Update |
| GitHub, through your `gh` login | Only with the GitHub panel on |
| `api.anthropic.com` | Only with Claude usage on: once at start, then hourly, plus when you tap the panel. Your local sign-in token is read and sent there, nowhere else, and never saved by TabDash. The usage endpoint is undocumented and could stop working. |
| `speed.cloudflare.com` | Only when you tap Speed test (10 MB) |
| Whatever your skins name | Only skins in your layout. The `example` skin, if you add it, calls `api.github.com` |

No telemetry. This is a personal project and isn't affiliated with Anthropic, GitHub or spacedesk.

## Build

```powershell
powershell -ExecutionPolicy Bypass -File build.ps1
```

That uses the C# compiler included with Windows and writes `dist\TabDash.exe`. `tools\make-icon.ps1` redraws the icon.

## Licence

[MIT](LICENSE)
