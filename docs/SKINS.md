# Skins

Every panel above the buttons is a skin. Edit a file, save it, and the dashboard picks it up within a couple of seconds. No restart.

```
%APPDATA%\TabDash\
  layout.json          which skins show, and where
  skins\
    network\skin.json  one folder per skin
    example\skin.json  a custom one to copy
```

**SETTINGS** has buttons to open the folder, edit the layout and reset to the defaults. Reset moves your files into a `backup-<date>` folder first.

> A skin can run programs and fetch web pages. Only install skins you've read, the same way you'd treat a script.

## layout.json

The canvas is 1280 x 800 and scales to your screen. The buttons start at y = 560.

```json
{
  "skins": [
    {"skin": "header",  "x": 0,  "y": 0,   "w": 1280, "h": 99},
    {"skin": "example", "x": 32, "y": 364, "w": 390,  "h": 192}
  ],
  "lines": [[32, 100, 1216, 1]]
}
```

- `skin` is the folder name. Anything outside the `w` x `h` box is cut off.
- Remove an entry to hide a panel. Add one to show it. Use the same skin twice if you want.
- `lines` are the dividers, as `[x, y, width, height]`.

## skin.json

```json
{
  "measures": {
    "temp": {"type": "web", "url": "https://example.com/api", "json": "sensors[0].temp", "every": 60}
  },
  "items": [
    {"type": "text", "x": 0, "y": 6,  "value": "SERVER", "size": 13, "color": "dim", "font": "semibold"},
    {"type": "text", "x": 0, "y": 30, "value": "{temp:0.0} °C", "size": 40, "empty": "--", "alertValue": "{temp}", "alertAbove": 70},
    {"type": "bar",  "x": 0, "y": 90, "w": 366, "value": "{temp}", "max": 100}
  ]
}
```

Positions are measured from the skin's top left corner.

### Item types

| type | Needs | Extra |
|---|---|---|
| `text` | `value` | `size`, `font` (`regular`, `light`, `semibold`, `icon` or any installed font), `align` (`left`, `center`, `right`), `valign: "middle"`, `max` characters, `empty` text, `zeroColor` |
| `bar` | `value`, `w` | `h`, `max` (100), `track` colour |
| `graph` | `value` or `source` | `w`, `h`, `max`, `points`. With `value` it records one sample a second. `source: "ping.history"` uses the built-in ping history |
| `box` | `w`, `h` | a filled rectangle |
| `list` | `source`, `items` | `rows`, `step` (pixels between rows). Its `items` can use each row's fields |

All types take:

- `color`: `fg`, `dim`, `faint`, `rule`, `accent`, `bg` or `#rrggbb`, or a value holding one such as `{color}`
- `show` / `hide`: a value name. The item shows or hides when it's true (not empty, not zero)
- `alertWhen`: a value name. `alertAbove` / `alertBelow`: numbers, checked against the item's value or `alertValue`. `alertColor` defaults to `accent`

### Filling in values

Write `{name}` or `{name:format}`. Formats are .NET ones (`0`, `0.0`, `HH:mm`, `dddd`) plus `speed`, `bytes` and `span` (seconds to `2h 05m`). If a value isn't available, the item shows `empty`, or nothing.

## Tapping and refresh pace

Tapping a panel reads its data again (not more than once in 10 seconds per built-in feed). Three optional keys at the top of `skin.json` change how it behaves:

```json
{"data": "claude", "every": 1800, "click": "refresh", "items": []}
```

- `data`: the built-in feeds the panel shows, separated by spaces: `link`, `ping`, `wifi`, `system`, `apps`, `claude`, `github`, `deadlines`, `calendar`, `notifications`. Without it the folder name is used (`network` means `link ping wifi`).
- `every`: seconds between reads of those feeds. `0` means once at start, then only on a tap. If two panels share a feed, the quicker timed one wins.
- `click`: `refresh` (default) or `none`.

Claude is read hourly and everything else keeps its usual pace unless `every` says otherwise. The shortest allowed for Claude is 300 seconds.

## Measures: your own data

| type | Keys |
|---|---|
| `command` | `run`, `args`. Runs hidden, without a shell, in the skin's folder. Stopped after 20 s |
| `web` | `url`. A plain GET |
| `file` | `path`, relative to the skin's folder or absolute |

All of them take `every` (seconds, default 60, at least 2, or 10 for web; 0 means once, then only on a tap). `%USERPROFILE%` style variables work in `run`, `args` and `path`.

By default the value is the whole text, trimmed. Narrow it with:

- `json`: a path such as `data.items[0].name`
- `regex`: the first capture group

The measure's name becomes a value (`{temp}`) and `{temp.error}` holds the last error. It's also a list source: a JSON array gives one row per entry (fields by name, or `{value}`), and plain text gives one row per line (`{line}`). Commands only run for skins that are in the layout.

For PowerShell:

```json
{"type": "command", "run": "powershell", "args": "-NoProfile -Command \"(Get-Process).Count\"", "every": 30}
```

PowerShell is heavy to start, so give it a long `every`.

## Built-in values

| Group | Names |
|---|---|
| Time | `now`, `message`, `message.focus` |
| System | `cpu`, `mem.used`, `mem.total` (GB), `mem.percent`, `uptime` (seconds), `disk.summary`, `disk.full`, `battery.present`, `battery.percent`, `battery.state`, `battery.low` |
| Network | `ssid`, `signal`, `ip`, `net.down`, `net.up` (bytes/s), `net.today` (bytes), `net.label`, `net.alert`, `ping`, `ping.failed`, `ping.loss` |
| Claude | `claude.on`, `claude.5h`, `claude.5h.reset`, `claude.week`, `claude.week.reset`, `claude.opus`, `claude.sonnet`, `claude.extra`, `claude.plan`, `claude.status`, `claude.error` |
| GitHub | `github.on`, `github.ready`, `github.unread`, `github.prs`, `github.review`, `github.status`, `github.error` |
| Deadlines | `deadlines.any` |
| Notifications | `notifications.on`, `notifications.count`, `notifications.status`, `notifications.error` |
| Calendar | `calendar.linked`, `calendar.any`, `calendar.status`, `calendar.error`, `next.title`, `next.label`, `next.countdown`, `next.detail`, `next.color` |

| List source | Row fields |
|---|---|
| `apps` | `name`, `memory` (bytes) |
| `disks` | `name`, `free` (GB), `percent` |
| `github` | `text` |
| `deadlines` | `days`, `due`, `what`, `urgent` |
| `notifications` | `app`, `title`, `body`, `line` (title and body), `age` |
| `calendar` (after the next event) | `when`, `title`, `where`, `color`, `soon` |
